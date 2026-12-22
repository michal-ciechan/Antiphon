# Retained test files pushed the Linux build output over the ceiling

Linux run `20261222-063355-46b6` counted 10,030 files in
`tests/Antiphon.Tests/bin/Debug/net9.0/` on slot `ws-06-d12`. The unchanged
CARD-1238 invariant requires fewer than 10,000. Both cuts passed in fresh worktrees.

| Linux Debug build | Files | `Own_output_stays_under_file_ceiling` |
| --- | ---: | --- |
| Previous cut `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`, fresh | 8,234 | Passed |
| Pin `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff`, fresh | 9,448 | Passed |
| Same pin, reused slot after the run | 10,060 | Failed |
| Same pin, isolated rebuild with only the output directory moved aside | 9,448 | Passed |

## Introducing commit/card

This required both a larger build and retained files. The fresh output grew by
1,214 files between cuts. Comparing relative paths after the Linux reference
folder rename accounts for the entire increase.

| Change | Additional files at the pin |
| --- | ---: |
| `c6d2c96761cc11bfa504b3bbf1572ff6ab153281` stages `ref-phonehome-census/` | 1,115 |
| `16107f54c5611dc65e096202dae28f1025cc2d6b` splits the HostCleanup native assemblies | 96 |
| `a8ff76ca43ad6fe3502168385f48289237ddd25a` adds Messaging.Client.Testing to the staged API keys dependencies | 3 |

`936a8d126bc68c272d675ca5612a54bfcdc47083` switched checkpoints to the
[standard warm output](../agent-steering-log.md#2026-12-21---rc-checkpoints-warm-builds-tracked-files-only)
and renamed Linux `refs/` to `compilation-references/` for CARD-2368. The reused
slot contained every path in the fresh build plus 612 others.

* 281 DLLs remained in `ref-apikeys-census/refs/`. Each had a counterpart in
  `compilation-references/`. [CopyStagedHelpers](../../tests/Shared/StagedHelpers.targets)
  copies current files and leaves obsolete destination paths in place.
* 330 files came from 33 directories under `.antiphon/acceptance/card-0467/`.
  [LandQueueRaceWorker](../../tests/Antiphon.Tests/TestHelpers/LandQueueRaceWorker.cs)
  writes relative to the working directory and retains both workers' results
  and logs. Thirty directories predated this run. The last three appeared
  at 06:46–06:47 UTC, accounting for the 30 files above the reported count.
* One HTML report remained in `ref-checkpoint-contracts-census/TestResults/`.

The 30 earlier directories, 281 DLLs and one report account for the 582 files
above the fresh count at failure. The directory timing explains the difference
between measurements. The run recorded the total only.

## Approving reviews

The commits identify no approving review. None of the 26 Review outcomes from
the previous cut through the failing group's launch identified these changes.
Approving task IDs, Full or Interim scope and executed selections remain unverified.

## Outside the selection

The [test](../../tests/Antiphon.Tests/Invariants/BuildOutputNestingTests.cs) is
already a Unit and RepositoryInvariant case in `CP-invariants-tests`. Its
recursive count includes every file under `AppContext.BaseDirectory`. A fresh
checkout lacks the accumulated queue results and obsolete staged references.
Selecting the same method there passed even with all the new dependencies.

## Cheapest pre-land check

`tests/Antiphon.Tests/Antiphon.Tests.csproj` → `/*/*/BuildOutputNestingTests/*`

Use the existing invariant selection on a reused Linux slot when assessing
output growth. A second selection on fresh output would miss this cause.

For recovery on an idle slot, preserve the old directory outside the checkout
before the next build. From the repository root, the diagnostic used

```sh
save=$(mktemp -d /tmp/antiphon-tests-bin.XXXXXXXX) &&
mv -- tests/Antiphon.Tests/bin/Debug/net9.0 "$save/"
```

With `obj/` intact, the isolated rebuild took 92 seconds. All diagnostic builds
and method runs used `scripts/antiphon build-slot`. The [checkpoint runner](../testing-and-build.md#checkpoint-runner-tool-card-0723)
checks tracked source in strict mode. Moving ignored output before a build
preserves independently valid receipts. Use a building checkpoint for the
[outstanding project rows](../orchestration-loop.md#rc-cut-receipts). A failed
report gives no credit to its green siblings, and a diagnostic run gives no rc credit.

## Exemption

None.
