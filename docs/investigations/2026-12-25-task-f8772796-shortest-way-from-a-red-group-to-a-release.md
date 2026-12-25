# Shortest allowed way from a red group to a publishable release (rc/2026-12-23)

Date 2026-12-25, about 18:30Z. Investigate task `f8772796`. Read only: no build, test, cut or launch. Code read at the rc pin
`ac430b2136b95d525827fead9a718a3127a83e21` (the live `rc/2026-12-23` tip, `git ls-remote` at 18:26Z). The CARD-2741 branch was read at
`5f9e9739787a61739a01437174a64297024e020a`. The fix was read at `5461b496d242ef0d2eb36bbbfc4b986e6c864e9f`. The only commands run were
`impacted-classes --release-uncapped` over four ranges and the task API reads listed under Evidence.

## Verdict

**The brief's premise is out of date.** Run `e9008ad2` will not end at 22:25Z. It died at 18:12:36Z with 39 of 181 groups done
(38 green, 1 red). The cause was its supervisor running inside the launch task's Job Object. Source: the goal of task `7d62d509`, created
18:16Z. 22:25Z was the projected end: 16:41Z plus 4.4 h times 1.3.

1. **A restart at the same pin cannot be published.** `7d62d509` is now preparing exactly that. The planner accepts old == new, because
   `merge-base --is-ancestor X X` exits 0 (`QualificationRestart.cs:78-79`). The executor would then run the groups. At the end, admission
   refuses `impact-ancestry`, because it requires `old != r.Sha` (`RcImpactCredit.cs:327`). Redirect `7d62d509` before it launches. Once a run
   is live, only the operator may stop it (`SKILL.md:30`, `release-gates.md:143`).
2. **No written rule and no code path lets a red group run again for credit at the same SHA.** No rule or code records a known failure
   either. The only way is a new pin that carries the fix.
3. **Recommended:** a new pin made of rc tip + fix `5461b496` + CARD-2741 (when Review `ad9efeb8` is clean). Plan the restart **from
   `f97c799e`**, not from the dead `e9008ad2`. About 19 to 25 groups run, about 1 h. The fallback without CARD-2741 runs about 181 groups,
   about 5.7 h.
4. **CARD-2741 must not be combined with a restart from `e9008ad2`.** That chain is refused `impact-plan-replay`, explained in B.

## A. Same candidate, same SHA

| Question | Rule | Code | Answer |
|---|---|---|---|
| Retry a group inside the run | No rule allows it. `release-gates.md:1271`: "no baseline-red waiver, retry loop or exclusion created solely to get past a failure" | No retry option exists in `NightlyRunOptions`, `NightlyTestsOptions` or `NightlyDispatch`. `NightlyReport.cs:543-547` only prints a manual rerun command. Admission takes exactly one result per group: a duplicate is `impact-duplicate-result` (`RcImpactCredit.cs:438`) | Not possible |
| Restart the stopped run at the same SHA | Step 3 exists only "after a fix ... journal the new pin" (`release-gates.md:133`) | The planner accepts it (`QualificationRestart.cs:78`). Admission refuses `impact-ancestry` (`RcImpactCredit.cs:327`) | Refused, but only at the end, after the run has spent its hours (disagreement on *when*) |
| A fresh run at the same pin: a first cut, or a restart planned from the older `f97c799e` | A fresh same-pin run is written only for an optimisation-only build failure (`release-gates.md:233`). A failed RC is "fix ... then retest that tip" (`:1423`). Fix: "the line's new tip is tested" (`:1146-1148`). Plus `:1271` | Admission reads only the requested run and its own chain (`ReleaseGatePublication.cs:107-109`, `RcImpactCredit.cs:364`). It never sees that group 114 failed at this SHA in `e9008ad2`. It would accept a green second result | **Rules and code disagree.** The code would credit a retried red. The rules forbid it. Do not use it for credit |
| Who | Launching runs: the orchestrator's standing authority, as practised for attempts 9 to 17. Stopping a live run: operator only | Not enforced | |
| How often | Impact groups: never. Cut checkpoints: "one recovery per failed group ... never loop" (`orchestration-loop.md:929`) | Linux admission rows need `reruns == 0` (`RcImpactCredit.cs:824`) | |

## B. A new pin with the test-only fix

**The fix.** `08180f0db6` and `5461b496d2` descend from the pin. They change **one** test file,
`tests/Antiphon.Tests/Scripts/PostLandEarlyWarningTests.cs`, and add a why-missed note. The brief said two test files. The fix merges
cleanly with CARD-2741: `git merge-tree` gives tree `7c96d5c084`.

**Cuts again: all of them.** A new SHA starts a new proof (`orchestration-loop.md:921`). A receipt on an older SHA has no credit
(`release-gates.md:430`). No receipt from an unaffected row can be reused at a new SHA, by rule or by code.
- Windows: `qualification-invariant-preflight --merge` (CARD-2706, `release-gates.md:119-129`) and the 31 Windows rows.
- Linux: the 61-row half.
- The CARD-2368 admission packs. The code binds `holder.sha`, `discovery.sha`, the report `commit` and the strict start and end commit to
  the run SHA (`RcImpactCredit.cs:785`, `:793`, `:802`). These packs are the **only** cut evidence the publish code reads. The 61 and 31
  rows are enforced by rule only.

**Selector, measured.** `impacted-classes --release-uncapped`:

| Range | Classes | Note |
|---|---:|---|
| `6b8fcd0f48..ac430b2136` (what e9008ad2 used) | 30 | |
| `6b8fcd0f48..5461b496` (fix only) | 31 | +`PostLandEarlyWarningTests` |
| `6b8fcd0f48..`(fix + CARD-2741, scratch merge `2d03be0405`, not pushed) | 31 | Identical to fix only. CARD-2741 adds no class |
| `ac430b2136..5461b496` | 3 | `PostLandEarlyWarningTests`, `TestFixtureCleanupGuardTests`, `TestLaneCategoryGuardTests` |

All four selections are complete: no incomplete reasons and nothing owed.

**Groups the restart would run.** e9008ad2's planner line was `failed=4 unrun=1 impacted-passed=13 skipped-passed=376` (18 rows). The
executor scheduled 181. Source: the `e9008ad2` report and CARD-2741.

| Way | Planner rows | Executor groups | Run time (f97c799e pace times 1.3) | Admission |
|---|---:|---:|---|---|
| B1. Fix-only pin, restart from the dead `e9008ad2`, with its carry | about 1 failed + about 142 unrun + impacted | about 146 to 183: 181, less any of the 38 greens the executor can match one-to-one | 4.6 to 5.8 h | Uncertain. Its prior is hard-killed, and `StoppedExecution` (`RcImpactCredit.cs:443-492`) needs an unresolved=false, contiguous, sealed journal |
| B2. Fix-only pin, restart from `f97c799e` | about 19: e9008ad2's 18, plus group 114 for `PostLandEarlyWarningTests` | about 181. Split-class and classless groups always run (`RcImpactSelection.cs:253-254`) | about 5.7 h | Same shape as e9008ad2, which an offline replay accepted |
| **B3. Fix + CARD-2741 pin, restart from `f97c799e`** | about 19 | **about 19 to 25.** Case-digest skip. Other split groups of a failed class still run (Review `ad9efeb8` brief) | **about 45 to 60 min.** CARD-2741: 17 groups ≈ 44 min | Expected to be accepted. The f97c799e link has no skip rows. 0c6601c5 is a first cut (release-uncapped) |
| B4. Fix + CARD-2741 pin, restart from `e9008ad2` | | about 217: the 214 carried rows lack `cases`, so `CarryMatch` fails (`QualificationRestart.cs@5f9e9739:177`) | | **Refused** `impact-plan-replay`. See below |

**Why B4 is refused.** Admission replays every restart link with the pin's code (`RcImpactCredit.cs:278`, `:364-367`). CARD-2741's
renderer writes `cases` on every skip row (`QualificationRestart.cs@5f9e9739:212`). e9008ad2's stored `restart-selection.json` has 376
skip rows without that field. Its bytes therefore differ from the replay, and admission stops at `impact-plan-replay`
(`RcImpactCredit.cs@5f9e9739:366-368`).

f97c799e had `skipped-passed=0 carried=0`, so its replay is unchanged. Its prior, 0c6601c5, was a fresh first cut, so only its range is
replayed. This is a code reading, not an executed replay. Step 6 below executes it.

**Intervening failure.** A restart from f97c799e passes over e9008ad2. That run executed group 114 and failed it, so the group was not
skipped there. `release-gates.md:148` requires "all intervening skips". The code does not check other attempts. It is safe here only
because the fix range impacts `PostLandEarlyWarningTests`, so group 114 runs. Confirm in step 5 that this group is in the `run` rows.

## C. Anything else

There is nothing else, by rule or by code.
- The code admits only `Passed` (`RcImpactCredit.cs:634`) and zero failure counters (CARD-1891, `release-gates.md:1228`).
- The platform skip roster tolerates skips only.
- A policy exclusion changes the policy hash, which forces requalification. It is also forbidden as an exclusion "solely to get past a
  failure" (`release-gates.md:1271`).
- The CARD-1350 precedent is explicit: operator acceptance "earns no `rc-release` credit and authorises no `publish-release`"
  (`release-gates.md:644-646`).

## Rules and code disagree

1. **Same-SHA restart.** The planner and executor accept it, and admission refuses it hours later (`QualificationRestart.cs:78` against
   `RcImpactCredit.cs:327`).
2. **Same-pin fresh run.** The code would credit a retried red. The rules forbid it (`release-gates.md:1271`, `:1423`).
3. **Restart past an intervening failed execution.** The rule needs all intervening skips (`:148`). The code checks only the chain it
   follows.
4. **"Tested from scratch."** The Fix paragraph says a partial run is never reused (`release-gates.md:1146-1148`). The CARD-2607 procedure
   carries passes, and the code implements carry (`:133-148`).
5. **Cut rows.** The 61 Linux and 31 Windows cut rows are required by rule. The publish code never reads them.

## Recommended way, in order

Times come from the task records of 2026-12-24 and 2026-12-25 (`GET /api/agent-tasks`).

| # | Step | Who | Time |
|---|---|---|---|
| 0 | Now: refine or cancel `7d62d509`. Tell it **not** to launch a same-pin restart (refused at `RcImpactCredit.cs:327`). The desktop must stay free for the new cut. If it has already launched, stopping it is the operator's call | orchestrator / operator | minutes |
| 1 | Wait for Review `ad9efeb8` (CARD-2741 round 1, dispatched 18:07Z). Clean: B3. Blocker: B2, the same steps without the CARD-2741 picks | orchestrator | Reviews took 16 to 55 min: about 18:30 to 19:05Z |
| 2 | One Merge onto `rc/2026-12-23` from tip `ac430b2136`. `cherry-pick -x 08180f0db6 5461b496d2` (test-only, direct to rc under the 2026-10-23 direction). On B3, also `cherry-pick -x b469f7d10e 5565756cbb 59e5fa0329 2ece55c4bc 55f74750d6 f9cccf7de8 5f9e973978`. Then `scripts/antiphon regenerate-derived-impact-index` and commit it if it changed, `land-graph-audit --check` under build-slot, and the three scans. Push fast-forward | Merge | 37 to 100 min in the records |
| 3 | In parallel at the new pin P: the Windows cut part (desktop: preflight `--merge --expected-source-sha P`, then the 31 rows), the Linux cut part (server2: 61 rows), and the CARD-2368 admission packs (Linux). Copy the briefs of `b4c83c42`, `a654f1d4` and `8d8de65c` with P | Custom × 3 | Windows 50 to 85 min. Linux 49 to 55 min, but 2 h 53 min on a busy host (attempt 17). Packs 15 to 22 min |
| 4 | `scripts\antiphon.cmd release-candidate --ref rc/2026-12-23 --release-root C:\Antiphon\releases`, then check the candidate id and SHA against `git ls-remote` | launch Custom | included in step 7 |
| 5 | From the candidate checkout at P: `scripts\antiphon.cmd qualification-plan-restart --stopped-run-directory C:\Antiphon\releases\candidates\rc-2026-12-23-6b8fcd0f48d5\logs\2026-12-25-0045-f97c799e --old-sha 6b8fcd0f48d5866b084e93deb6539fef304314ee --new-sha P --repo <checkout> --output-directory <empty> --source-candidate-id rc-2026-12-23-6b8fcd0f48d5 --carry <f97c799e attempt dir>\restart-carry.json`. Expect COUNTS of about failed 4, unrun 1, impacted 14. Check that the group holding `PostLandEarlyWarningTests` is a `run` row | launch Custom | minutes |
| 6 | Replay the credit decision offline for P ← f97c799e ← 0c6601c5, with the tools of `task-e9008ad2\credit-src`. It must accept before launch. On B3, also check the executor's scheduled count against the planner rows | launch Custom | about 15 min |
| 7 | Start through `Win32_Process` Create (`SKILL.md:300`) and prove the run is outside every Job Object. Arguments: the printed `LAUNCH` plus `-Ref rc/2026-12-23 -Profile rc -Trigger rc -ExpectedSha P -RunId <new> -ReleaseRoot C:\Antiphon\releases -StateRoot ... -LogRoot ...` | launch Custom | f97c799e launch task took 36 min in all, including a 4 min 23 s build |
| 8 | The run: B3 about 19 to 25 groups, about 45 to 60 min. B2 about 181 groups, about 5.7 h | | |
| 9 | `publish-release --candidate-id <id> --impact-run <runId> --release-root C:\Antiphon\releases --checkout-root <checkout> --what-if`, then without `--what-if`. Promotion is separate | **human only** | |

**Projected.** B3: Merge about 20:00Z, cuts by 21:00 to 23:00Z, run done about 22:40Z to 00:40Z. B2: run done about 03:00 to 05:00Z.
Everything up to step 7 can be prepared now, because no native run holds the desktop. A human must decide to stop any run already
launched, and must publish and promote.

## Remaining uncertainties

- I did not see the e9008ad2 run directory (desktop). The B1 count and its journal admissibility are unmeasured.
- The B3 group count assumes the pin plans groups with the same UIDs as f97c799e. e9008ad2 found that 214 groups planned identically
  across `6b8fcd..ac430b21`. The one new test in `PostLandEarlyWarningTests` should change only group 114.
- B3 admission is a code reading. Step 6 is the executed check.
- Group 114's first-arm Windows result (`Result_read_rejects_an_exclusive_holder_and_shares_a_writer`) is unproven on Windows (Debug
  `587c520a`).

## Evidence

- Tasks:
  - `e9008ad2`: report; launched 16:26:31Z; COUNTS; 181 groups to run and 214 carried.
  - `7d62d509`: goal; the run died at 18:12:36Z.
  - `f97c799e`: 395 groups, `skipped-passed=0`, 10.2 h estimate, 4 min 23 s build.
  - `0c6601c5`: a fresh first cut from base `48fcd5ec`.
  - `587c520a`: the fix.
  - `ad9efeb8`: CARD-2741 Review.
  - Cut tasks `b1f942b2`/`4ac5b3dd`, `1544922f`/`cf11ad60`/`5a641f6e`, `b4c83c42`/`0a90bae1` and `a654f1d4`/`8d8de65c`, for their timings.
- CARD-2741 card text: the plan says 17 groups, the executor runs about 178; 4.2 h against 44 min.

## Not done, noted

- Fix idea, CARD-2741 (for Review `ad9efeb8`): replay a pre-CARD-2741 restart link in its stored format, without `cases`, so that an
  existing chain stays admissible.
- Fix idea, planner: refuse `old == new` in the planner itself, so that a same-SHA restart fails in seconds and not at admission.
