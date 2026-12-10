# Desktop evidence cleanup (Tier B), 2026-12-10

Task 2e87fc62 (Custom, desktop). Authority: the operator's "Delete that" (2026-12-10), which covers the Tier B list in
`docs/investigations/2026-12-10-desktop-disk-census.md` (branch `feat/card-task-d49acaac`, 667ae7750). This task retries
bf5fe97c and e3dc7b5a, which died at launch before they deleted anything. The authority already covered the deletion, so
the run went ahead without asking.

## Outcome

| Class | Removed | Bytes freed | Failed | Skipped (kept) |
|---|---:|---:|---:|---:|
| 1. `C:\Antiphon\releases\candidates` rc lines before rc/2026-12-07.23 | 40 dirs | 25,241,676,902 (23.51 GiB) | 0 | 6 |
| 2. `C:\src\Antiphon\.antiphon\rolling-server2` finished rollout runs | 348 dirs | 9,215,797,321 (8.58 GiB) | 0 | 41 |
| 3. Other old evidence | 30 dirs | 4,114,117,379 (3.83 GiB) | 0 | 5 |
| **Total** | **418** | **38,571,591,602 (35.92 GiB)** | **0** | **52** |

Free space on C: was 581,497,315,328 bytes (541.6 GiB) before the execute run and 619,768,254,464 bytes (577.2 GiB)
after it, a gain of 38.27 GB. The gain is slightly less than the logical bytes freed because other sessions kept writing
during the 11-minute run.

The run took build-slot lease `368e3a65-4348-488f-9943-c3934df5adc0` and held it for 683 s. It used
`scripts/antiphon build-slot --label evidence-cleanup -- pwsh -NoProfile -File docs/investigations/2026-12-10-desktop-evidence-cleanup.ps1 -Mode Execute -OutDir <worktree>\.antiphon\evidence-cleanup`
and exited 0. The script is committed beside this report. The log, plan and result JSON are in the worktree's gitignored
`.antiphon/evidence-cleanup/` directory.

## Method

The Execute run rebuilt every list from scratch at 10:25Z. Each directory was then re-verified immediately before it
was deleted:

- `[IO.Path]::GetFullPath(path)` equals the string.
- The parent equals the class root.
- The leaf matches the class pattern.
- The path is a directory and not a reparse point.
- The path is not under `C:\Antiphon\worktrees`, not `.git`, not `.removing-*` and not `releases\checkout-*`.

Deletion used `Remove-Item -LiteralPath <path> -Recurse -Force` on one exact path at a time, followed by a check that
the path was gone.

The plan scan also excluded, without exception:

- Any tree containing a reparse point.
- Any tree containing a `.git` entry.
- Anything with an entry younger than 48 hours.

**Holder check.** `handle.exe` is present, but in this non-elevated session it cannot see other processes: it did not
even report the shell's own working-directory handle. The script therefore uses a rename probe. It renames the directory
to `<leaf>.cleanup-probe-2e87fc62` and back, and deletes only if both renames succeed. I tested this in a scratch
directory first. NTFS refused the rename both while a file inside was open (FileShare.ReadWrite) and while another
process had a subdirectory as its working directory; it allowed the rename once both were released. No process command
line referenced any of the roots (checked with `Win32_Process.CommandLine`). No probe failed, so none was skipped as held.

## Class 1: credit-consumer analysis

The following code reads `C:\Antiphon\releases\candidates`:

- `ReleaseGateCredit.CandidateRoot(releaseRoot, candidateId)` (`scripts/lib/Antiphon.Nightly/ReleaseGateCredit.cs:305`)
  resolves `<releaseRoot>\candidates\<candidateId>` for **one** candidate id. `CreditStore("rc-release", ...)` reads and
  writes that candidate's own `complete-green.json`. `CandidatePaths` adds that candidate's own `candidate.json`,
  `release-manifest.json` and `publish.json`. Its callers, `ReleaseCandidate.cs:381` and `ReleaseCut.cs:337`, also
  address only the candidate they were given. A credit for rc23 or newer therefore reads only the rc23+ directory, and
  no deleted directory can change it.
- `ReleaseSelectionAttempt` (`attempts/<runId>`) and `RcQualificationStatus` (`candidates/<id>/candidate.json`) are also
  scoped to a single candidate.
- `ReleaseSelectionBaseline` reads `<releaseRoot>\baselines\*.json` and the `candidateRoot` named inside each receipt.
  `C:\Antiphon\releases\baselines` does not exist on this host, so nothing pointed into a deleted candidate.
- `OperatorRcStatus.PreviousRunsByStart` enumerates `candidates\rc-*\logs\*` to find **previous** runs for the status and
  ETA projection. It now sees only the rc23 to rc27 runs. That is enough history for the projection; it is not a credit
  input.
- The CARD-2082 timing export (`docs/superpowers/plans/2026-11-26-card-2082-export-windows-timing.ps1`) enumerates the
  whole root. It is a one-off measurement tool that has already been run, and it is not a gate.

**Cross-references from the kept runs.** I scanned every `.json`, `.txt`, `.md`, `.cmd` and `.ps1` file under 20 MB in
the following locations for any `rc-YYYY-MM-DD[.N]-<sha12>` name:

- The rc23 to rc27 candidate directories.
- `restart-plan-*-rc25/26/27`.
- `state-*` and `task-9d694af1`.

Every name they reference is rc23 or newer, with one exception. `rc-2026-12-07.23-45a97f99ef44\logs\2026-12-06-1948-eec4ac16\prior-failures.json`
names `sourceCandidateId: rc-2026-12-07.21-d40e7ac19f98`. That file is a self-contained stopped-run seed with its
payload embedded. The source candidate id is only matched as a string
(`PriorFailureHistory.cs:766`, `QualificationRestart.cs:189`) and is never resolved to a path. The live run 9d694af1
(rc27, pin 3a7c7940) references only rc25 and rc27.

**Eligibility rule.**

- The leaf must be `rc-<date>[.<n>]-<sha12>`, with the line strictly before `rc/2026-12-07.23` (an earlier date, or
  2026-12-07 with n < 23).
- If `candidate.json` exists, it must parse, its `candidateId` must equal the leaf, its `ref` must equal the line, and
  its `createdAt` must be before rc23's (2026-12-06T19:35:23Z).
- The five oldest lines (rc-2026-11-20 to rc-2026-11-24) predate `candidate.json`; they contain only `attempts`,
  `coordination` and `logs`. For these, the proof is the line name plus every entry predating rc23 (newest 2026-11-17).

**Skipped:**

- rc23, rc24, rc25, rc26 and rc27 (kept by rule).
- `rc-2026-12-08-f896e7e5878d` (70 MB). It was created on 2026-11-30 and never pushed (`pushed: false`). However, its
  line `rc/2026-12-08` still exists on origin, and both its name and its `cutUtc` (2026-12-08) sort after rc23, so I
  could not prove it belongs to an older line. The census counted it among its 41 directories; deleting it is the
  caller's call.

## Class 2: rule

Only `c727<12 hex>` run directories were in scope, matching the census. Each `Server2RollingDeploy` invocation writes a
fresh `rolling-server2/<runId>`. Nothing reads old run directories: `RetireRunnerVolumes` only creates new
`manual-retire-*` roots there.

A run directory was removed only when all of the following held:

- Its newest entry was older than 7 days (cutoff 2026-12-03T10:25Z).
- It was not one of the 5 newest directories.
- It had at least one top-level JSON receipt that parsed.
- A successful retire-temp **apply** is recorded at or after its newest entry. An apply is a run whose `host-jq-*.json`
  phase is `retire-temp`, whose `c590-result.json` is `accepted:true, exit:0`, and whose
  `retire-temp-runner.manifest.json` has `recycle.dryRun:false`.

The applies used were these 14:

- c7273fcf74e29db7 (10-10)
- c727d050a42ca608 (10-11)
- c7276395b1ed1471 (10-18)
- c72773d82e4642c2 (10-20)
- c727375426ea60f0 (10-30)
- c727df99df5267d4 (11-04)
- c7277f01cb01e5bb (11-07)
- c7273dc3379359b0 (11-12)
- c727427d0e04b039 (11-13)
- c72734a3f0c00bc7 (11-15)
- c72768f1b22fd5ac (11-18)
- c727d67079c1c43a (11-22)
- c727bb772b0ec749 (11-23)
- c727539316445c8d (12-07)

The removed runs span 2026-09-30 to 2026-11-23 14:31Z; the last of them is the 11-23 retire-temp apply itself. The
12-07 rollout (deploy-temp c727c849be38f4b0 at 12:27Z, then drain-old c72747f4f897f6bf at 12:38Z) has **no**
retire-temp yet, so it is unfinished. It and the other 12-07 runs are kept.

**Skipped (41):**

- 22 non-`c727` directories outside the census scope: `manual-retire-20261029T022320Z`, `preserved-residue` and 20
  `task-*` directories.
- 10 `c727` run directories with no parseable JSON receipt (some are empty).
- 9 newer than 7 days: all from 12-07, 5 of them the newest five, 4 of those in the unfinished rollout.
- The 3 loose files in the root (`retire-temp-53b32920.log` and two `task-bf698cf6` reports) were left alone, because
  only directories are deleted.

## Class 3: rule

The scope was limited to these entries:

- The census-named entries under `C:\src\Antiphon\.antiphon`: `retirement-tooling`, `server2-rescue-20261016`,
  `investigations`, `review-927ba091`, `review-f4617673` and `c481r5-evidence`.
- The subdirectories of `C:\Antiphon\evidence`, `C:\Antiphon\traces` and `C:\Antiphon\repair-evidence`.

Loose files in `C:\Antiphon\evidence` were left alone. An entry was removed when all of the following held:

- Its newest entry was older than 7 days.
- No running process command line contained its path.
- No live tracked file on `origin/master` names `<parent>\<leaf>` or `<parent>/<leaf>`. `docs/investigations`,
  `docs/superpowers`, `docs/cards` and `docs/archive` were excluded from that search because they are historical records
  of finished work.

Two cases needed a decision:

- `retirement-tooling` is named in `docs/docker-stack.md:736`, but only as the export path to avoid (the doc says to use
  `C:\rt\<8 hex>`). It holds the 2026-11-16 export `db58473...` and its refused attempt. That rollout ended with the
  11-18 apply, so the directory was removed.
- `C:\src\Antiphon\.antiphon\investigations` (0.42 GB, 162 `.git` entries) and `C:\Antiphon\evidence\task-a7b2b64a`
  (0.02 GB, 9 `.git` entries) contain nested `.git` entries, so they were **kept** under the no-`.git` rule. Removing
  them needs explicit authority for the nested repositories.

The other skipped entries are `code-67a63a4f`, `gh57-f329a8c8` and `rc23-b1e42f50`, all newer than 7 days.

## Not touched

- `C:\Antiphon\worktrees` (delegate 1d33362c owns it), including the `.removing-*` folders.
- `C:\Antiphon\releases\checkout-*`, `restart-plan-*`, `state-*`, `task-*` and `.antiphon-test-evidence`.
- The rc23 to rc27 candidate directories and `rc-2026-12-08-f896e7e5878d`.
- The land-verify store, any `.git`, databases, Docker volumes, secrets, the main checkout's sources and its untracked
  patch files.

No `git gc` or `git clean` was run.

## Directory lists

#### Class 1 removed

| Path | MB | Newest entry | Why it qualified |
|---|---:|---|---|
| `C:\Antiphon\releases\candidates\rc-2026-11-20-b559bfba2e9a` | 1,658.4 | 2026-11-15 03:17Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-11-21-64e3d78c487d` | 1,673.4 | 2026-11-15 19:54Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-11-22-a71c45ab4d57` | 652.3 | 2026-11-16 10:03Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-11-23-9b98828eb34e` | 675.5 | 2026-11-16 23:56Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-11-24-870a93d21f2b` | 752.4 | 2026-11-17 16:17Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-11-25-38c64361b903` | 0.0 | 2026-11-17 17:24Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-11-26-29ba0c5002e6` | 760.9 | 2026-11-18 10:13Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-11-28-997f9b8d9ffc` | 764.1 | 2026-11-19 09:58Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-11-29-26a99f1a747d` | 779.9 | 2026-11-20 07:34Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-11-30-493bee0ee3af` | 0.0 | 2026-11-20 22:53Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-11-30-b02b4ea7ae80` | 0.0 | 2026-11-21 05:46Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-11-30-bd34a7ff6da9` | 780.3 | 2026-11-22 02:46Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-01-ac8339c754a8` | 340.2 | 2026-11-22 13:15Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-02-39ac64c90b1c` | 392.3 | 2026-11-22 20:33Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-03-ecc9bfaa5bfa` | 780.9 | 2026-11-23 12:15Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-04-6ed4cb58cd75` | 789.7 | 2026-11-24 23:28Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-05-2fd61b643ea4` | 795.9 | 2026-11-26 05:27Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-06-0cfc4ac1ffb4` | 802.5 | 2026-11-26 22:36Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07-5c0883bf203d` | 803.7 | 2026-11-27 14:07Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.10-3ecb45aa0c84` | 662.6 | 2026-12-03 05:24Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.11-f8b06df900d6` | 68.4 | 2026-12-03 06:55Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.12-0e239f211bb6` | 702.3 | 2026-12-03 13:10Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.13-4b91279067fe` | 852.1 | 2026-12-03 21:08Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.14-ad6f0774ab09` | 0.0 | 2026-12-04 05:10Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.15-03e34e9af845` | 149.3 | 2026-12-04 06:39Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.16-70943277ed84` | 951.8 | 2026-12-04 16:30Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.17-b89ff1942252` | 73.9 | 2026-12-04 17:25Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.18-ed2b32710f38` | 70.3 | 2026-12-04 18:24Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.19-eff591c5fa28` | 1,002.1 | 2026-12-05 05:40Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.2-6061d46905fc` | 70.1 | 2026-11-30 20:31Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.20-2a09b97083b7` | 883.2 | 2026-12-05 15:58Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.21-d40e7ac19f98` | 978.2 | 2026-12-06 03:54Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.22-cb252b851eac` | 0.7 | 2026-12-06 18:59Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.3-0b71794b64ef` | 1,098.1 | 2026-12-01 12:33Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.4-d116f09a5b62` | 1,103.1 | 2026-12-01 23:39Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.5-5c60f9ad61df` | 70.1 | 2026-12-02 00:03Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.6-695e65b51f51` | 71.4 | 2026-12-02 05:06Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.7-1732062b9db6` | 987.4 | 2026-12-02 14:39Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.8-9aa8b1d25d0e` | 209.9 | 2026-12-02 16:25Z | rc line before rc/2026-12-07.23, candidate.json verified |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.9-a62c131c663e` | 865.0 | 2026-12-03 00:10Z | rc line before rc/2026-12-07.23, candidate.json verified |

#### Class 1 skipped

| Path | MB | Newest entry | Reason kept |
|---|---:|---|---|
| `C:\Antiphon\releases\candidates\rc-2026-12-07.23-45a97f99ef44` | 1,041.2 | 2026-12-07 06:35Z | line-not-before-rc23(rc/2026-12-07.23);created-not-before-rc23 |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.24-2657344218a2` | 946.3 | 2026-12-07 21:34Z | line-not-before-rc23(rc/2026-12-07.24);created-not-before-rc23 |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.25-250e8b48a460` | 501.0 | 2026-12-09 14:34Z | line-not-before-rc23(rc/2026-12-07.25);no-candidate.json-and-content-not-before-rc23;younger-than-48h |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.26-6d4113b32627` | 72.1 | 2026-12-09 15:09Z | line-not-before-rc23(rc/2026-12-07.26);no-candidate.json-and-content-not-before-rc23;younger-than-48h |
| `C:\Antiphon\releases\candidates\rc-2026-12-07.27-3a7c7940793e` | 922.7 | 2026-12-10 04:18Z | line-not-before-rc23(rc/2026-12-07.27);no-candidate.json-and-content-not-before-rc23;younger-than-48h |
| `C:\Antiphon\releases\candidates\rc-2026-12-08-f896e7e5878d` | 69.9 | 2026-11-30 16:44Z | line-not-before-rc23(rc/2026-12-08) |

#### Class 2 removed

| Path | MB | Newest entry | Why it qualified |
|---|---:|---|---|
| `C:\src\Antiphon\.antiphon\rolling-server2\c72702b7266619e6` | 0.3 | 2026-10-09 22:36Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72703fb2b2db310` | 0.1 | 2026-10-18 14:53Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72706fd42c0189d` | 0.1 | 2026-10-08 23:36Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72707d7f46a7ce1` | 0.1 | 2026-10-26 15:35Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727086853901d8b` | 0.0 | 2026-11-06 23:32Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727087128177b8a` | 0.1 | 2026-10-26 20:43Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72708e6bad9b7dc` | 214.1 | 2026-11-16 00:10Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7270ab68deeaf57` | 0.0 | 2026-10-18 14:51Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7270b62adefae0b` | 0.1 | 2026-10-27 03:56Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7270b773082da9d` | 0.0 | 2026-11-21 03:05Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7270beb692cc682` | 0.0 | 2026-10-25 21:43Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7270cceee64b414` | 0.0 | 2026-10-11 10:41Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7270d0bac748f0e` | 225.0 | 2026-11-21 04:16Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7270d9519f25754` | 0.0 | 2026-11-03 19:56Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7270e7ffa126f95` | 0.4 | 2026-10-11 12:15Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7270ee6b781e78f` | 0.0 | 2026-10-11 10:41Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7270f002ac075ba` | 0.0 | 2026-10-16 17:40Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7271021885d834d` | 0.0 | 2026-11-16 13:59Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727112d5232623b` | 0.0 | 2026-11-18 01:35Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7271255c2a3c452` | 0.0 | 2026-10-07 14:58Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7271420208e68b9` | 0.0 | 2026-10-02 12:07Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727142831e89905` | 0.1 | 2026-11-13 07:29Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727142a19961c94` | 0.0 | 2026-11-15 06:55Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72714bee184d61d` | 0.0 | 2026-10-26 13:04Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72715b11cd41b60` | 0.0 | 2026-10-05 05:55Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7271602a057f2b0` | 0.0 | 2026-10-06 13:13Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72716155becf48a` | 0.1 | 2026-10-08 23:57Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727162885224096` | 0.2 | 2026-11-13 10:40Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727172352da0557` | 1.9 | 2026-11-03 16:11Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727175f067eb897` | 0.1 | 2026-11-22 13:59Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727177b384894ef` | 0.2 | 2026-11-12 10:46Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72717cc579ea596` | 0.1 | 2026-10-27 12:29Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727189620691f46` | 0.0 | 2026-11-03 15:06Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727190df59e1e7d` | 0.1 | 2026-10-08 12:01Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7271910e0b25abb` | 0.0 | 2026-09-30 17:01Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72719e82daffb35` | 0.0 | 2026-11-22 13:58Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7271a419dca8453` | 0.1 | 2026-10-27 12:34Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7271b5490537309` | 0.0 | 2026-10-11 14:24Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7271f7a59a533e8` | 0.0 | 2026-10-11 09:24Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727203e2d3f3bbc` | 0.0 | 2026-11-20 23:18Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727210cce35cb9c` | 0.0 | 2026-10-09 09:42Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72721ffbe14c3d9` | 0.0 | 2026-10-18 10:43Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72723161fcc4860` | 0.0 | 2026-10-07 14:58Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72724f3f2dfd7b8` | 1.0 | 2026-10-17 15:19Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7272511ff3390cb` | 0.1 | 2026-09-30 00:08Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727257c38e39c43` | 0.1 | 2026-10-29 22:29Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727266df1265799` | 0.1 | 2026-10-26 16:53Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727289e43c7b795` | 0.0 | 2026-10-26 20:41Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7272958ec48bb66` | 0.1 | 2026-10-02 20:14Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7272a8f8ed4a423` | 0.0 | 2026-11-03 09:52Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7272cafbc5f17b3` | 221.0 | 2026-11-18 05:00Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7272cbf61a08847` | 0.0 | 2026-10-25 21:38Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7272d7884949a76` | 0.1 | 2026-10-18 11:46Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7272de409bdfb3b` | 0.0 | 2026-11-03 23:57Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7272ea216ac93ae` | 235.3 | 2026-11-22 07:49Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7272ef6627cdcbb` | 0.1 | 2026-10-29 02:31Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7272fa4a72de028` | 209.6 | 2026-11-12 13:54Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727307536536077` | 0.0 | 2026-10-16 15:42Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72732390d79bb69` | 0.1 | 2026-10-30 00:49Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72732577c4b774f` | 0.0 | 2026-10-11 04:32Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727332c0062fd81` | 0.1 | 2026-10-30 01:04Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727336b902116b8` | 0.0 | 2026-10-11 13:13Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7273463bea08fa2` | 0.0 | 2026-10-05 22:40Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72734a3ce7aaa1f` | 0.0 | 2026-10-09 23:20Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72734a3f0c00bc7` | 213.9 | 2026-11-15 11:52Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72734ac6e17d680` | 106.5 | 2026-11-13 18:53Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7273562875ef171` | 0.0 | 2026-11-03 23:51Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727360ed950272c` | 0.1 | 2026-10-30 00:52Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72736437f9ec8a4` | 0.0 | 2026-11-21 04:01Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72737212c842bba` | 0.0 | 2026-11-22 07:33Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727375426ea60f0` | 0.9 | 2026-10-30 01:16Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72737a9b4c10a82` | 0.0 | 2026-10-16 11:08Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7273839fc31bbff` | 0.1 | 2026-10-19 17:55Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72739abd7bda8ed` | 0.0 | 2026-11-06 22:14Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7273aa24950448a` | 0.0 | 2026-10-27 22:56Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7273c2ebee3950f` | 0.0 | 2026-10-18 11:52Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7273d260d8ec740` | 0.1 | 2026-10-30 00:55Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7273dc3379359b0` | 211.7 | 2026-11-12 14:04Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7273fcf74e29db7` | 0.6 | 2026-10-10 12:09Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727405a511c7a2f` | 0.0 | 2026-09-30 00:14Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727408350e55077` | 0.1 | 2026-11-22 09:37Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72741c8b8383ad0` | 0.0 | 2026-11-03 23:51Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274265c1996440` | 0.0 | 2026-10-26 16:20Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727427d0e04b039` | 218.6 | 2026-11-13 19:36Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72742befb6bdb1b` | 0.1 | 2026-10-08 12:28Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72742dca2d055f0` | 582.1 | 2026-11-22 08:09Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72742e16cf66ee3` | 0.0 | 2026-11-03 11:02Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72743c9d4f3448f` | 0.0 | 2026-11-04 01:23Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727452f5b0b8e22` | 0.0 | 2026-11-22 07:39Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274539b7108aaf` | 0.0 | 2026-11-20 23:24Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72746b26f63b2b2` | 0.1 | 2026-10-28 17:53Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72746e397622517` | 0.0 | 2026-10-28 10:53Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72747008a95b004` | 0.3 | 2026-10-09 19:30Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72747cfe803789c` | 0.0 | 2026-10-27 03:16Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72747dceddc3245` | 241.5 | 2026-11-23 13:43Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72748b41670704f` | 0.0 | 2026-11-03 11:06Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274a48ed9ac9cd` | 0.0 | 2026-10-19 15:57Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274aeaa51dc996` | 0.1 | 2026-10-18 12:04Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274b41ad6b6b7e` | 0.1 | 2026-10-27 22:46Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274baa7007efea` | 0.1 | 2026-10-25 21:43Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274bec4c2a3dc6` | 0.0 | 2026-11-22 14:26Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274c454a5d0336` | 0.1 | 2026-10-20 06:25Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274ce5efe71b27` | 0.1 | 2026-10-27 23:42Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274d00798a4e66` | 101.3 | 2026-11-04 02:13Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274d7963dc53bb` | 0.1 | 2026-10-29 17:32Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274e1c27f7412e` | 0.0 | 2026-11-13 10:38Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274eb160edf80e` | 0.0 | 2026-10-27 22:30Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274ec9e0eca0d5` | 0.0 | 2026-10-17 21:04Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274ef9a5f1d658` | 0.0 | 2026-11-12 10:32Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274face79c3313` | 0.2 | 2026-11-21 01:42Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7274fcbd4c007c2` | 0.2 | 2026-10-29 17:48Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7275058e9744a15` | 0.1 | 2026-10-17 06:18Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72751afffec1d1e` | 0.0 | 2026-11-15 23:35Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72751cefa8337ef` | 0.0 | 2026-10-26 15:36Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72752471bb4aaf6` | 194.0 | 2026-11-07 00:54Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727529c7927e826` | 0.0 | 2026-10-02 16:50Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7275377347d308b` | 0.0 | 2026-11-18 01:17Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727539478ff8b89` | 0.0 | 2026-10-18 10:56Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72755108b4cf1a3` | 0.1 | 2026-10-09 07:35Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727567502ab72d0` | 0.0 | 2026-10-11 06:14Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72757002dcd0f83` | 0.1 | 2026-11-03 19:59Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727572d74c3d7ab` | 0.0 | 2026-10-18 11:29Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727593d1b3c9ccf` | 1.5 | 2026-10-27 07:03Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7275b842ba5c1ed` | 0.0 | 2026-11-16 13:31Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7275bd104d70fdb` | 0.6 | 2026-10-20 06:28Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7275c8685ffd5da` | 0.1 | 2026-10-18 10:40Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7275c94b6a235d4` | 1.1 | 2026-10-29 23:48Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7275cf6bb39c6cb` | 0.0 | 2026-10-11 10:58Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7275d69a2806254` | 0.0 | 2026-11-15 08:52Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7275ea2c0aa5ba9` | 0.1 | 2026-10-29 02:31Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7275f2c60f16c7e` | 0.0 | 2026-10-20 20:01Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7275f72850c602d` | 0.6 | 2026-10-20 06:57Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7275f8c16a2dd4c` | 0.0 | 2026-10-05 23:07Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7275f99c4566f48` | 0.0 | 2026-10-17 04:41Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7275ff9b5a7d5ba` | 0.0 | 2026-11-16 15:41Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72760e6cb5224fc` | 0.8 | 2026-10-29 00:10Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727618127f406cb` | 112.2 | 2026-11-18 06:13Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727618b2ba6ed10` | 0.0 | 2026-10-17 23:57Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727621e366cb0e9` | 0.1 | 2026-10-26 17:26Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7276395b1ed1471` | 0.5 | 2026-10-18 15:09Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7276398496f0ade` | 0.0 | 2026-10-26 17:27Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72763f974eb59de` | 101.4 | 2026-11-04 04:21Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7276484138a629e` | 0.0 | 2026-11-03 08:18Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72766a41a067e76` | 0.0 | 2026-11-03 07:59Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72766b99d7b4884` | 0.0 | 2026-10-17 22:55Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727676499a853c6` | 0.6 | 2026-10-09 11:10Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72767f488a51b2e` | 0.0 | 2026-11-15 23:35Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7276867a249474e` | 0.0 | 2026-10-07 08:11Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7276883235ce4c6` | 0.0 | 2026-10-09 07:22Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72768f1b22fd5ac` | 330.9 | 2026-11-18 12:23Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727691e6b2e44c0` | 0.0 | 2026-10-02 22:53Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727692a143d16de` | 0.0 | 2026-10-17 21:53Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7276a98b0ff0d23` | 0.0 | 2026-11-16 15:11Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7276b1505dc7650` | 0.1 | 2026-11-03 19:55Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7276beaee89b4eb` | 0.1 | 2026-10-26 20:29Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7276c0c13034b0b` | 0.0 | 2026-10-16 18:08Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7276c73a1812b76` | 663.3 | 2026-11-18 05:52Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7276cd550c1f039` | 113.4 | 2026-11-21 04:21Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7276df48eadfb37` | 0.0 | 2026-11-12 10:30Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7276f04d5302f63` | 0.0 | 2026-11-06 22:46Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7276f79dbb1eca7` | 0.0 | 2026-10-27 11:27Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7276f8268bf2408` | 0.0 | 2026-11-18 04:47Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72770930594b7dc` | 0.0 | 2026-11-12 12:26Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72771494e944fc5` | 0.0 | 2026-11-16 13:31Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727714ba17d77e4` | 0.0 | 2026-10-29 22:30Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727717ad33e7c3e` | 0.0 | 2026-10-19 16:16Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727727675c15e1c` | 0.1 | 2026-10-16 18:12Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72772e8bf4b81d6` | 0.0 | 2026-11-06 22:09Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72773d82e4642c2` | 0.6 | 2026-10-20 20:35Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72773d8d7336e71` | 0.0 | 2026-11-15 08:25Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7277436529484b8` | 0.1 | 2026-10-27 03:17Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72774c8d9abfd79` | 0.1 | 2026-10-27 22:58Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72774e05e2dde0a` | 0.2 | 2026-10-02 08:44Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72776a318e2add3` | 0.0 | 2026-10-20 20:00Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72776db5b86f975` | 0.0 | 2026-11-07 00:40Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72778175a41489f` | 0.0 | 2026-10-18 00:35Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727792044b327e2` | 0.0 | 2026-10-11 07:55Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727798ceffe303c` | 0.0 | 2026-10-11 12:01Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7277a3d02add293` | 211.8 | 2026-11-15 11:40Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7277ac048ef66dc` | 92.4 | 2026-11-04 04:24Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7277c07121b80d4` | 0.2 | 2026-10-25 16:02Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7277c87dc27ad73` | 0.1 | 2026-11-03 20:00Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7277c8a8f675e2b` | 219.8 | 2026-11-18 12:11Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7277cdf6990cee6` | 0.2 | 2026-11-13 10:42Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7277f01cb01e5bb` | 195.9 | 2026-11-07 01:07Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7278085a8cf058d` | 0.3 | 2026-11-15 08:54Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72780acd981d4d6` | 0.0 | 2026-11-18 03:57Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727810ca5b12d76` | 0.1 | 2026-10-28 10:50Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727811f116febd1` | 0.2 | 2026-10-26 15:44Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72782f393265d54` | 0.0 | 2026-10-26 12:09Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7278395e02612e3` | 0.0 | 2026-10-08 12:01Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7278491563cc58a` | 0.0 | 2026-10-28 10:53Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72785500b37e535` | 0.0 | 2026-10-11 05:28Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72786baaacba311` | 0.0 | 2026-10-09 09:43Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7278781d7e07294` | 1.0 | 2026-10-19 22:27Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7278850b26e2f71` | 0.1 | 2026-10-16 19:02Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7278c6ffbc6aee3` | 0.0 | 2026-11-03 07:59Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7278cd95711a2be` | 0.1 | 2026-10-07 15:01Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7278cf2abfebbf1` | 0.0 | 2026-11-22 14:04Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7278d5150eea401` | 0.0 | 2026-11-20 23:18Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7278e6c69b0f0a0` | 0.0 | 2026-10-11 12:00Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7278f2d395a635e` | 0.0 | 2026-11-03 16:08Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7278f9067b67c90` | 0.0 | 2026-10-11 07:55Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7278fa4b19a4da6` | 0.1 | 2026-10-29 17:33Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727912dd8274b5d` | 0.0 | 2026-10-07 08:12Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72791650f2f4b12` | 0.3 | 2026-11-15 08:55Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72791dac230f7e6` | 0.0 | 2026-10-16 11:08Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72793df512a9200` | 0.1 | 2026-10-26 12:08Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72794069299fada` | 0.0 | 2026-10-11 12:00Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72797556bd9dba4` | 0.0 | 2026-11-15 23:57Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7279843180b2ece` | 0.2 | 2026-11-03 09:51Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727988087c39238` | 0.0 | 2026-10-08 23:35Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72798eab7dcb4b7` | 0.1 | 2026-11-21 02:48Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727997fa193d81a` | 118.2 | 2026-11-22 15:31Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7279a38a3b685b4` | 0.1 | 2026-10-29 20:17Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7279a422817a165` | 0.1 | 2026-10-19 16:14Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7279a63e71274ce` | 0.1 | 2026-11-18 01:31Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7279af1275b4287` | 0.0 | 2026-11-22 08:36Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7279c7fa87435b2` | 0.0 | 2026-10-16 15:37Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7279d17d6fba06a` | 0.0 | 2026-10-08 12:00Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7279d66a08f2538` | 0.0 | 2026-11-21 01:45Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7279e090afaf71d` | 0.0 | 2026-10-19 14:25Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7279e6863293f86` | 0.0 | 2026-10-26 12:09Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7279e8340d16bd0` | 0.1 | 2026-11-13 06:45Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7279fa60cdb3480` | 0.0 | 2026-10-18 10:56Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7279fb23ff24de3` | 0.1 | 2026-11-15 07:17Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727a047200160e8` | 0.0 | 2026-10-18 10:43Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727a1a24a24769d` | 0.0 | 2026-10-06 13:13Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727a1f82f2ababd` | 0.1 | 2026-10-17 10:04Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727a3d1d51fa8ed` | 0.0 | 2026-11-13 06:06Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727a3ee724ec026` | 0.0 | 2026-10-11 05:28Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727a5a42943762c` | 0.0 | 2026-10-11 12:00Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727a5fe96a9e898` | 0.2 | 2026-10-11 13:27Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727a6666a514644` | 0.1 | 2026-10-20 20:07Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727a9d3facd97dd` | 0.0 | 2026-10-17 21:06Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727abfa5dcdea6d` | 0.1 | 2026-10-19 18:35Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727ac6f3f8854b3` | 0.0 | 2026-11-06 22:09Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727adab8ba8cf34` | 0.1 | 2026-10-09 07:23Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727ae7f7904bd3d` | 0.1 | 2026-10-11 10:56Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727af590e43c835` | 0.1 | 2026-10-05 22:48Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727b0296d46db1c` | 0.6 | 2026-10-20 06:17Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727b203a596f0f1` | 0.0 | 2026-10-06 03:09Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727b75e8f3a357f` | 0.1 | 2026-10-29 20:50Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727b92e5fd75552` | 0.6 | 2026-10-20 02:16Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727b95d22fa0d71` | 0.0 | 2026-11-15 23:53Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727ba52c13fece1` | 0.1 | 2026-11-03 19:54Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727bb772b0ec749` | 363.5 | 2026-11-23 14:31Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727bb84e2142ef1` | 0.0 | 2026-10-11 11:55Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727bb8ea11af659` | 0.0 | 2026-10-11 06:15Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727bc742a3246d7` | 0.0 | 2026-10-09 15:50Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727bca9d4f051fe` | 110.0 | 2026-11-18 06:46Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727bd55dbbb972c` | 0.0 | 2026-11-13 06:53Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727bd8e328671bc` | 244.4 | 2026-11-23 14:16Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727bdd48c872a82` | 0.1 | 2026-10-25 21:38Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727be3620835edd` | 0.0 | 2026-10-06 03:09Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727be6488f1c452` | 214.1 | 2026-11-16 00:38Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727bf87d446b1fb` | 0.2 | 2026-09-30 08:10Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727bffb880cb84d` | 0.0 | 2026-10-09 22:51Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c02f8f81a042` | 0.0 | 2026-11-13 06:18Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c048097a31e6` | 0.0 | 2026-11-15 06:55Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c0694aee24ef` | 223.3 | 2026-11-18 05:10Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c0ab31d27fa4` | 0.0 | 2026-10-07 14:58Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c0c1c941d608` | 0.0 | 2026-10-16 17:40Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c0d0c4a7d199` | 0.0 | 2026-11-15 07:25Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c1b8247b5eab` | 109.9 | 2026-11-18 05:16Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c23f8f3835a0` | 113.5 | 2026-11-21 04:29Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c26617241aab` | 0.1 | 2026-10-28 18:07Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c43a3493155a` | 0.0 | 2026-10-08 12:00Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c4889ac42342` | 0.0 | 2026-11-12 13:46Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c5351f8523dd` | 0.0 | 2026-11-06 22:14Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c56d6ab88bad` | 0.0 | 2026-10-05 10:41Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c583d609ffdf` | 0.0 | 2026-11-18 01:17Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c5ac080d83a0` | 0.1 | 2026-10-30 00:46Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c631b9bc5acc` | 235.2 | 2026-11-22 08:18Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c7332bea4d20` | 0.0 | 2026-10-09 09:42Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c83118e34c8d` | 0.0 | 2026-11-03 23:55Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c8e792bf8940` | 598.6 | 2026-11-23 14:06Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c9c64f998fc5` | 0.0 | 2026-10-29 17:56Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727cb56f213782e` | 0.1 | 2026-10-18 11:54Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727cdeefdbf4c3f` | 0.0 | 2026-10-27 22:30Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727ce33eabc1a49` | 0.1 | 2026-10-17 12:20Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727ceb329f59c3e` | 221.1 | 2026-11-18 05:32Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727cfbc7bea28e6` | 0.0 | 2026-11-07 00:41Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727d050a42ca608` | 0.4 | 2026-10-11 14:30Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727d186a0fda983` | 0.0 | 2026-10-09 12:33Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727d1c9ec44b4d0` | 0.1 | 2026-10-26 13:07Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727d2eab3d70d34` | 0.0 | 2026-10-17 21:22Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727d4567c544398` | 0.0 | 2026-10-26 20:21Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727d5643274de87` | 0.1 | 2026-10-26 20:26Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727d5770d4bf76d` | 0.0 | 2026-10-18 10:45Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727d67079c1c43a` | 471.1 | 2026-11-22 08:35Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727d6e34a3c6075` | 0.0 | 2026-10-11 11:58Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727d740dfe9218d` | 0.0 | 2026-10-29 02:31Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727d77c942e6e6e` | 0.0 | 2026-10-16 15:42Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727d85a6a38ac57` | 0.0 | 2026-10-11 12:01Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727d981f220c47b` | 0.0 | 2026-10-11 10:46Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727db8348b8c82a` | 0.1 | 2026-10-29 21:53Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727dcb8a85620e7` | 0.6 | 2026-10-20 20:28Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727ddaeacc85a62` | 0.0 | 2026-10-20 06:26Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727ddc855095ab9` | 0.1 | 2026-10-02 11:04Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727de5b0878e6b6` | 0.6 | 2026-10-19 22:32Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727de92cd220c2a` | 0.5 | 2026-10-18 10:28Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727df2a8acdaf93` | 0.8 | 2026-10-27 23:32Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727df99df5267d4` | 201.8 | 2026-11-04 07:13Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727dfebeab2d117` | 0.0 | 2026-11-03 15:12Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e1dbc9dd02d7` | 0.0 | 2026-11-18 06:26Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e2276123cc58` | 0.0 | 2026-10-17 06:33Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e2376ff83743` | 0.0 | 2026-11-12 12:30Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e2ed27bb27b6` | 0.0 | 2026-10-29 17:33Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e39d23f9f3ca` | 0.0 | 2026-10-11 04:31Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e3ade311620e` | 194.6 | 2026-11-04 06:40Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e5269bca698d` | 0.1 | 2026-10-17 08:07Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e5502d9487e2` | 0.0 | 2026-10-25 15:51Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e667bc21b8bb` | 0.2 | 2026-10-28 18:03Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e686e18a8a18` | 0.0 | 2026-10-09 07:22Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e6f58e09a415` | 0.0 | 2026-10-07 08:11Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e81ce041ca91` | 0.1 | 2026-10-17 12:13Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e9c742a15604` | 0.0 | 2026-11-16 00:03Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727eac45eb3347d` | 0.1 | 2026-11-15 23:49Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727ec72aea9dda5` | 0.2 | 2026-11-06 22:34Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727ecc526805947` | 0.0 | 2026-11-13 07:37Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727ed49b918bf84` | 0.2 | 2026-10-11 13:28Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727ed8725fe6162` | 106.9 | 2026-11-13 18:16Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727ed8c53ed3dda` | 0.3 | 2026-10-11 13:44Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727ee25f2c5e140` | 0.2 | 2026-10-16 17:58Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727ee637658c7b9` | 0.1 | 2026-10-25 15:51Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727efd66aab09ff` | 0.0 | 2026-10-30 00:57Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727f0667c686579` | 0.0 | 2026-10-11 09:24Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727f0980336033e` | 216.2 | 2026-11-13 19:19Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727f0c03ef18f4d` | 0.0 | 2026-10-11 11:57Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727f1ad5c7bf942` | 0.2 | 2026-10-11 13:18Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727f215659d62e1` | 0.0 | 2026-10-19 14:25Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727f25a4429510c` | 0.0 | 2026-11-12 10:53Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727f3a9e33e4617` | 0.0 | 2026-10-19 15:57Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727f40d601ff14e` | 0.0 | 2026-10-17 04:46Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727f4504ecb42d1` | 0.0 | 2026-10-11 04:31Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727f4655fedda03` | 0.2 | 2026-10-11 13:29Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727f60b9f9c3a53` | 0.0 | 2026-11-22 15:06Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727f87e5c828bee` | 0.0 | 2026-10-28 18:07Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727f93cf88c5cd8` | 0.0 | 2026-11-22 09:43Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727f9d680aea7fa` | 0.0 | 2026-11-22 07:33Z | phase=check-host-jq; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727fa0180cd0d55` | 0.1 | 2026-10-29 19:31Z | phase=redeploy-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727fb10fa473252` | 0.0 | 2026-10-08 23:35Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727fb7fbc588181` | 0.1 | 2026-11-16 13:43Z | phase=deploy-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727fc28cf0f31f0` | 0.1 | 2026-10-27 12:32Z | phase=drain-temp; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727fcd304f35570` | 0.0 | 2026-11-16 13:49Z | phase=drain-old; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727fe4456f7f041` | 0.0 | 2026-10-18 14:59Z | phase=n/a; >7d; a later successful retire-temp apply is recorded |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727ffc28ef5620d` | 0.4 | 2026-10-11 14:26Z | phase=retire-temp; >7d; a later successful retire-temp apply is recorded |

#### Class 2 skipped

| Path | MB | Newest entry | Reason kept |
|---|---:|---|---|
| `C:\src\Antiphon\.antiphon\rolling-server2\c7270ce11dadae7f` | 0.0 | 2026-12-07 11:48Z | one-of-5-newest;newer-than-7d;no-later-retire-temp-apply(rollout not finished) |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7271b4dc434caa6` | 0.0 | 2026-10-02 11:12Z | no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72723bfb7d8808b` | 0.0 | 2026-09-30 16:56Z | no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7272a4afc922d01` | 0.0 | 2026-12-07 11:37Z | newer-than-7d |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7273385756564d8` | 0.0 | 2026-10-02 09:30Z | no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\c7273fa0a69f6ab7` | 0.1 | 2026-12-07 11:52Z | one-of-5-newest;newer-than-7d;no-later-retire-temp-apply(rollout not finished) |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727422efd8da455` | 0.0 | 2026-09-30 16:56Z | no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72747f4f897f6bf` | 0.0 | 2026-12-07 12:38Z | one-of-5-newest;newer-than-7d;no-later-retire-temp-apply(rollout not finished) |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727539316445c8d` | 0.0 | 2026-12-07 11:48Z | one-of-5-newest;newer-than-7d |
| `C:\src\Antiphon\.antiphon\rolling-server2\c72775342e112df7` | 0.0 | 2026-10-02 23:05Z | no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c7f69118c9fa` | 0.0 | 2026-12-07 11:37Z | newer-than-7d |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727c849be38f4b0` | 0.3 | 2026-12-07 12:27Z | one-of-5-newest;newer-than-7d;no-later-retire-temp-apply(rollout not finished) |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727cca44dcd5a84` | 0.0 | 2026-09-30 00:19Z | no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727cce6e249be6b` | 0.0 | 2026-10-02 22:27Z | no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727d5e4899cb753` | 0.1 | 2026-12-07 11:41Z | newer-than-7d |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727d9af075f0a19` | 0.0 | 2026-10-02 16:59Z | no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e2d54dd3cc62` | 0.0 | 2026-09-30 00:19Z | no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e485d4bdf54a` | 0.0 | 2026-12-07 11:38Z | newer-than-7d |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727e49540cf1020` | 0.0 | 2026-10-03 09:48Z | no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\manual-retire-20261029T022320Z` | 1.2 | 2026-10-29 02:24Z | not-a-c727-run-dir(out of census scope) |
| `C:\src\Antiphon\.antiphon\rolling-server2\preserved-residue` | 7.9 | 2026-10-27 00:16Z | not-a-c727-run-dir(out of census scope);no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-17747e6f` | 0.0 | 2026-11-13 06:46Z | not-a-c727-run-dir(out of census scope);no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-1d297147` | 14.7 | 2026-10-26 20:45Z | not-a-c727-run-dir(out of census scope) |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-2c094db2` | 0.0 | 2026-10-27 13:03Z | not-a-c727-run-dir(out of census scope) |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-3dab2568` | 0.0 | 2026-11-12 14:04Z | not-a-c727-run-dir(out of census scope);no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-4cc68126` | 0.0 | 2026-11-13 18:20Z | not-a-c727-run-dir(out of census scope);no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-54433f95` | 0.0 | 2026-10-26 20:30Z | not-a-c727-run-dir(out of census scope) |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-596575d9` | 0.2 | 2026-11-13 10:43Z | not-a-c727-run-dir(out of census scope) |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-5acd776c` | 0.1 | 2026-10-27 07:05Z | not-a-c727-run-dir(out of census scope) |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-5ad731a7` | 0.0 | 2026-11-13 19:38Z | not-a-c727-run-dir(out of census scope);no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-5fe56985` | 0.0 | 2026-11-12 12:30Z | not-a-c727-run-dir(out of census scope);no-readable-json-receipt |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-68b1f356` | 0.0 | 2026-11-13 07:37Z | not-a-c727-run-dir(out of census scope) |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-825fe9a4` | 0.0 | 2026-10-26 15:45Z | not-a-c727-run-dir(out of census scope) |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-9a3ab147` | 0.0 | 2026-10-26 15:16Z | not-a-c727-run-dir(out of census scope) |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-c86455d5` | 0.0 | 2026-10-26 16:54Z | not-a-c727-run-dir(out of census scope) |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-c880c5e4` | 7.0 | 2026-10-27 03:19Z | not-a-c727-run-dir(out of census scope) |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-dc5aa8b7` | 0.0 | 2026-11-12 10:47Z | not-a-c727-run-dir(out of census scope) |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-f5f12deb` | 0.0 | 2026-10-26 17:28Z | not-a-c727-run-dir(out of census scope) |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-fb2b95ad` | 0.1 | 2026-10-26 21:01Z | not-a-c727-run-dir(out of census scope) |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-fce2b4a6` | 0.0 | 2026-10-27 11:28Z | not-a-c727-run-dir(out of census scope) |
| `C:\src\Antiphon\.antiphon\rolling-server2\task-fd74c8ec` | 0.2 | 2026-10-26 21:40Z | not-a-c727-run-dir(out of census scope) |

#### Class 3 removed

| Path | MB | Newest entry | Why it qualified |
|---|---:|---|---|
| `C:\Antiphon\evidence\c2140-88692829` | 32.5 | 2026-11-30 07:25Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\card-task-0726e42d` | 13.3 | 2026-10-05 23:22Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\code-479200c0` | 0.8 | 2026-11-28 12:07Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\d5bb407c` | 148.4 | 2026-11-29 19:36Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\debug-d6e592bc` | 40.3 | 2026-11-29 04:07Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\desktop-cleanup-4b63abcc` | 445.9 | 2026-11-05 14:54Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\desktop-cleanup-cfccf493` | 66.9 | 2026-11-05 06:19Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\desktop-cleanup-e601cbb4` | 26.2 | 2026-11-05 05:33Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\desktop-worktree-cleanup-64dc1fff` | 0.3 | 2026-09-25 02:06Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\desktop-worktree-cleanup-ab435579` | 0.2 | 2026-09-25 03:07Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\desktop-worktree-cleanup-b75a3769` | 0.0 | 2026-09-25 01:07Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\desktop-worktree-cleanup-pass4` | 0.1 | 2026-09-25 03:59Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\desktop-worktree-cleanup-pass5` | 0.2 | 2026-09-25 08:17Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\native-3cfa87ec` | 14.5 | 2026-11-29 16:55Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\repair-11c8c4ad` | 3.8 | 2026-11-28 07:43Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\review-041e7a39` | 5.4 | 2026-11-28 10:47Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\review-90006f8b` | 0.6 | 2026-11-28 04:56Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\server-cpu-trace-2026-09-25` | 384.3 | 2026-09-25 13:55Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\server2-redeploy-20260926T000225Z` | 0.1 | 2026-09-26 00:09Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\task-1a45ebdb` | 16.1 | 2026-11-28 01:19Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\task-acace01a` | 3.0 | 2026-11-28 04:03Z | older than 7 days; no live reference |
| `C:\Antiphon\evidence\verified-stop-7540fb7e` | 1.9 | 2026-11-28 15:26Z | older than 7 days; no live reference |
| `C:\Antiphon\repair-evidence\card-2137-28a17e79` | 154.7 | 2026-11-29 23:29Z | older than 7 days; no live reference |
| `C:\Antiphon\traces\2026-11-13` | 402.0 | 2026-11-14 00:36Z | older than 7 days; no live reference |
| `C:\Antiphon\traces\2026-11-14` | 222.2 | 2026-11-14 00:51Z | older than 7 days; no live reference |
| `C:\src\Antiphon\.antiphon\c481r5-evidence` | 100.8 | 2026-09-15 22:07Z | older than 7 days; no live reference |
| `C:\src\Antiphon\.antiphon\retirement-tooling` | 1,138.5 | 2026-11-16 12:50Z | older than 7 days; no live reference |
| `C:\src\Antiphon\.antiphon\review-927ba091` | 110.7 | 2026-09-15 20:14Z | older than 7 days; no live reference |
| `C:\src\Antiphon\.antiphon\review-f4617673` | 105.8 | 2026-09-15 18:36Z | older than 7 days; no live reference |
| `C:\src\Antiphon\.antiphon\server2-rescue-20261016` | 484.2 | 2026-10-17 08:21Z | older than 7 days; no live reference |

#### Class 3 skipped

| Path | MB | Newest entry | Reason kept |
|---|---:|---|---|
| `C:\Antiphon\evidence\code-67a63a4f` | 25.5 | 2026-12-09 23:01Z | newer-than-7d |
| `C:\Antiphon\evidence\gh57-f329a8c8` | 0.0 | 2026-12-09 23:21Z | newer-than-7d |
| `C:\Antiphon\evidence\rc23-b1e42f50` | 5.5 | 2026-12-07 10:34Z | newer-than-7d |
| `C:\Antiphon\evidence\task-a7b2b64a` | 16.9 | 2026-10-23 22:54Z | contains-.git |
| `C:\src\Antiphon\.antiphon\investigations` | 425.3 | 2026-10-19 17:12Z | contains-.git |


--- next stage ---
next: none
handoff: Cleanup done. Open decisions for the caller: rc-2026-12-08-f896e7e5878d (70 MB, unpushed abandoned cut whose line sorts after rc23), and the two evidence trees with nested .git entries (.antiphon\investigations 0.42 GB, evidence\task-a7b2b64a 0.02 GB).
artifact: docs/investigations/2026-12-10-desktop-evidence-cleanup-report.md
