# Why old Antiphon cards remain in Review

**2026-12-23 · Task 0cba44c5 · Confirmed from card revisions and task settlements.** Of 234 Review cards, five were excluded. The [three tables of evidence and closing text](../../.antiphon/task-0cba44c5.md) account for the remaining 229 once each. There are 51 published candidates for closure, 101 with an actionable next stage, 59 on hold and 18 superseded. This was a read-only board investigation.

## First five starts

1. **CARD-2126 · Investigate · origin/master · 2–3 h.** Measure current free space, evidence growth and Postgres exposure after the disk-full crash. The last investigation lacked Linux samples. Heartbeat support has since landed.
2. **CARD-2549 · Debug · origin/feat/card-task-a6ef199b · 1–2 h.** Determine what remains to land the terminal lease release. The third review was clean. The Merge helper now conflicts in three files and a later attempt hit provider sign-in refusal.
3. **CARD-2440 · Investigate · origin/master · 1–3 h.** Trace the unhandled server2-temp cold-reset exception in revision 13. Quarantine recovery and visibility landed. CARD-2541 owns activation.
4. **CARD-2269 · Plan · origin/master · 3–5 h.** Use the existing disk census and share measurements with CARD-2126. The December incident recurred after the November crash. Evidence retention still needs a plan. Leave execution off.
5. **CARD-2144 · Plan · origin/master · 2–3 h.** Address the remaining case where an unacknowledged canceled resume can hold a workspace indefinitely. The reviewed repair covered stop retries.

## What put the cards there

In `server/Application/Services/CardWorkTransitionService.cs:141–165`, a dispatched open task selects InProgress. Otherwise, the newest unambiguous successful settlement selects Review. This decision uses task status and time. It does not require a particular role, a clean technical verdict or a publication on master. The orchestrator owns closure under `docs/orchestration-loop.md:2391–2410`. These two decisions explain how a reviewed plan, a published fix and an unfinished incident share one column.

The most recent transition to Review records a successful task settlement on **227 of 229** cards. CARD-2473 r1 explicitly requests human review of task `7afc1b30`. CARD-0512 r4 records an old investigation. Examples from the stored rows illustrate the distinction.

- CARD-1954 r2 on November 17 names Plan `24cbd9e1`. Revision 4 names Review `82a03c61`. Its clean verdict concerns the plan at `5c92d5d83f00e488583aee50a6ad8bbd4b51462a`. Implementation acceptance remains open.
- CARD-2639 r10 on December 22 records “Task 86375ba7 (Review) settled Succeeded” with no other open work. The separate publication row for `c9798cb4` gives `Landed` to `refs/heads/master` at `d9d5b06290fefd27cf9d24193314f2bf4bd5dfd7`. The ten positive controls remain pending.
- CARD-2398 r8 on December 10 names Review `77f40e4c`. The land record for `b6eb5014` resolves to master at `1c15bd3f`. The verdict leaves 23 controls pending and activation with the operator.
- CARD-2440 r12 on December 19 records successful Review `8aa1db50`. Revision 13 explicitly says “left open on purpose” and identifies trace `0HNQMGG09D9ME:00000003` as unexplained after `32d32c81`. The incident recorded five quarantined directories against a limit of four.

## Evidence for the first five

- CARD-2126 records 25 MiB free at the November 28 crash. Task `1fcc0995` later saw 395 GiB free of 901.5 GiB but no Linux disk-watch samples. CARD-2269 records a second exhaustion on December 3 and a volume extension. Its Review `1a3ddc72` covers a read-only census. Master contains the heartbeat work at `45525060`. The defaults in `server/appsettings.json:199–210,257–275` set an 85% alarm threshold and 20 GiB hold and leave both retention and temporary sweeps in dry run. Current production settings and free space remain unverified.
- CARD-2549 recorded zero free slots out of 14 and six leases for terminal tasks. Final R3 `10eb1929` approved owner `6d19132a` via `e17f38ee` at `b01380e947fcb184bced5d247568ee5dfc627c4f`. Helper `a6ef199b` reported a clean merge tree against `076d28c36cee2a0e27c175857d2c91b21b4400ed`. Task `f1af14a3` reports `provider_sign_in_required`. Repeating `git merge-tree --write-tree origin/master 6dc81c4f1a180b2c417a034ecb1c55e53b752e2f` at the evidence tip produced conflicts in `scripts/lib/Antiphon.LiveLane/LiveLaneInputDigest.cs`, `tests/derived-impact-index.json` and `tests/test-execution-policy.json`. That result concerns the helper branch. The reviewed source and the helper tip are different commits.
- CARD-2440 r13 distinguishes the untraced exception from recheck activation. The latter depends on the effective ScheduledExecute setting and rollout. No live prevention claim follows from the land.
- CARD-2144 names two residual findings after CARD-2129. Review `f272647e` covers the stop-retry change on master at `12f1fb2a`. In `server/Application/Services/SessionReconciliationService.cs:199–225`, a negative acknowledgement or failure to complete cancellation skips consumer release. Exceptions leave the cancellation pending. This retry loop supplies no overall deadline.

## Coverage and limits

The assignment covers a whole column, so the investigation filename uses the task identifier. Board `8988ca03-7414-47ad-b0b6-51556c701703`, Review column `bf342f7c-07c1-42d3-b172-0480e917ac9c`. Complete `scripts/antiphon card list --board Antiphon --status Review --json` snapshots around 23:34 and 23:57 UTC on December 22 and 00:06 on December 23 each returned 234, `truncated=false`. CARD-2676 left and CARD-2294 entered between the first two observations. The 229 included identifiers stayed the same.

Excluded by request as active at assignment — CARD-2294, CARD-2676 and CARD-2677. Operator holds — CARD-2437, CARD-2132, CARD-2133, CARD-2134, CARD-2135, CARD-2136, CARD-2161, CARD-2640, CARD-2620, CARD-2094 and CARD-2151. Only 2294, 2677, 2094, 2133 and 2151 were in the final 234. No other Review card had an open delegate in the board-scoped check including specialist tasks.

I checked full card text, relationships and 2,542 revisions, including the latest failure report in r55 for CARD-1726, whose description is empty. I used the card CLI and batched the same read requests by GUID for all cards (`scripts/lib/Antiphon.Nightly/CardCli.cs:714–720,791–798,1182`). This CLI has no `delegate history` verb. I used the board-scoped task list and individual task reads in `docs/antiphon-api.md:553–584`. The join yielded 1,487 task summaries and 1,404 detail records for recent work, reviews and publication evidence. Seventy-six cards had no directly linked Review task. An unlinked review may exist. The deployed API rejected the CLI’s `review-publications` lookup with `validation_failed`.

I checked `git log origin/master --grep=CARD-nnnn`, master ancestry, task receipts and rebased patches at `2a799bef58352d3980296b25bbca85f85482a80f`. For the 51 A rows, 25 have a structured master land, five have older Merge evidence, and 21 have matching stable patch IDs in master history plus the reviewed task history. The paired commits in the tables allow repeating the comparison with `git show <commit> | git patch-id --stable`. A patch match establishes the cited change only. A title hit or absence of one alone cannot establish publication.

A is a publication classification. Before a Done move, check the applicable final acceptance, deployment and pending companion requirements in `docs/orchestration-loop.md:2399–2408,3270–3296`. A complete search for “Post-land verification:” returned nine titles and no exact companion title for this set. Other links or differently named records may exist. Historical Interim scope is identified where relevant and confers no new landing authority. Some B reviews concern an existing publication. Recover the reviewed range and prior outcome first, respecting the three-round limit in `docs/orchestration-loop.md:966–980`.

No board transitions, dispatches, host changes, builds or tests were performed. Counts of checks in the tables come from existing reports. Effort estimates cover only the named next stage and exclude waiting for a host or a decision. The evidence explains the column contents without establishing a defect in the transition service.
