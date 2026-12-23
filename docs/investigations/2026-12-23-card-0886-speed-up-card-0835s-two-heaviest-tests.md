# CARD-0886 — Speed up CARD-0835's two heaviest tests

**Keep open for Plan.** On master `f2b0681bebf5f4ea3bc2defbd3f937f88193c6c3`, the checkpoint test already shares a Git seed and runs in process. The landing test still builds 42 harnesses. Neither the paired timing gates nor the positive controls have been demonstrated. No server restart or runner rollout is involved.

Antiphon card history r3–6 records TestDesign success, Code dispatch `d662028c` and a label edit. CARD-0835 is Done. Board searches by either exact method name returned only CARD-0886. The saved Code tip `25fa817b3a13202fe8c16d4125d48e24af135084` is outside master's ancestry.

## What still costs time

Desktop RC run `23091e6c` at `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff` has identical affected methods and landing helpers to the inspected master. Under `C:\Antiphon\releases\candidates\rc-2026-12-22-48fcd5ec169a\logs\2026-12-22-0916-23091e6c\`, both TRX results passed.

| Method | TRX row | Seconds |
|---|---|---:|
| V-21 `recovery_and_resume_recheck_source_assertion` | `antiphon-ordinary-all-group-47.trx:259` | 90.464 |
| V-8 `C835_DriftAndReuse` | `antiphon-ordinary-all-group-119.trx:125` | 5.958 |

V-21 runs sequentially. The card's 36 cases omit published cleanup. Splitting the recorded interval at database drops 24 and 36 gives these approximate group times, including teardown.

| Loop in `tests/Antiphon.Tests/Application/CheckpointSourceApprovalTests.cs` | Cases | Seconds | Git starts |
|---|---:|---:|---:|
| Ordinary, lines 88–153, controlled Git | 24 | 33.821 | 0 |
| Self recovery and adoption, lines 155–219 | 12 | 27.319 | 72 |
| Published cleanup, lines 221–276 | 6 | 29.325 | 84 |

Source under the same `logs\` root is `timing-23091e6c\chunk-913777ebbbce0fc2c77a7efeb5be218f4c32c05b0d1d0a38b1130b8815f8ea43\cases-37568-bcff3914b4474f39bfc1d4df6b14b426.jsonl:14,79`. The complete row records 42 pool acquisitions, 42 drops, 156 Git processes and zero dropped phases. Exclusive process time was 30.830 s, database time 2.731 s and unattributed time 56.904 s. The trace cannot assign that remainder to setup or prove that reuse alone halves elapsed time.

Under `tests/Antiphon.Tests/TestHelpers/`, each harness acquires an isolated database, builds services, seeds and disposes them (`LandingProtocolHarness.cs:44–56,224–228`, `LandingSafetyHarness.cs:49–58,471–476`). Database pooling and a Git template already exist (`TestDbFixtureLifecycle.cs:423–453`, `LandingGitFixture.cs:55–86`). Recovery still pushes source and adoption creates and pushes another worktree branch (V-21 helper, lines 279–300). The 3,386 wait spans include in-process calls (`LandingGitFixture.cs:361–393`).

V-8 now makes 13 row calls across seven private copies of one seed. `tests/Antiphon.Tests/Scripts/RunCheckpointSourceScriptTests.cs:180–249,544–550,598–609,625–668` calls `Program.RunAsync` with a fake driver. Seed sharing landed in `87b29785cabb8454477dd767a5da25075e0ca795` and in-process execution in `3937ffdb7f4502c1b08bcb97c83e805fd4f10b55`. Same-count edits moved to head diagnostics (112–131). Strict mode refuses dirty starts before the driver (226–248).

## Why October stopped

At the saved tip, `.antiphon/task-d662028c.md:5–20,50–64` records Linux CP-3 at `8179b3b20409b69e4616dad57c5123782f691222`. F-1 through F-4 failed before reset. F-5 through F-8 passed. The fixture required EF's table and foreign-key name pairs to match **every** foreign key in PostgreSQL's public schema (`TestHelpers/CheckpointSourceApprovalFamily.cs:42–63,132–147` under the test project at that SHA).

The clone inherits migrations (`TestHelpers/TestDbFixtureLifecycle.cs:47–64,108,312–314`). EF maps single-column relationships (`server/Infrastructure/Data/AppDbContext.cs:1186,1302`). Migration `server/Migrations/20260518102948_AgentQueuesFoundation.cs:226–262` deliberately adds two more constraints in SQL to enforce same-card and same-run ownership. Those two extra names alone force inequality. The failure did not report the full set difference. Today's `server/Migrations/20261128220532_Baseline.cs:7281–7290` retains both. The old 111-table check also precedes comparison, while today's model snapshot has 237 distinct `ToTable` mappings.

## Verification evidence still missing

The [October plan](../superpowers/plans/2026-10-01-card-0886-heavy-test-speedup-plan.md) lines 193–231, 251–285, 408–410 and 449–492 describe an older tree.

- **CP-1/2 and CP-5/6.** October's accepted Linux baselines overlapped other builds. No after samples exist there. The desktop RC groups cannot prove a 50% reduction for each method both idle and under 24 burners, or the 138.6 s idle ceiling for the original 23. Matching exact original names gives 19 passes totaling 160.478 s across groups 47, 83, 119, `checkpoint-contracts-all-group-2` and `checkpoints-all-group-1`. V-1, V-3, V-5 and V-22 no longer match.
- **Census.** Those six classes' C835 results now split across Antiphon.Tests (33), Antiphon.Tests.Checkpoints (19) and Antiphon.Tests.Checkpoints.Contracts (13). See the respective project files at lines 315, 36 and 32–33 and the TRX class rows. The original single-project count of 26 cannot certify this selection. Counting lexical Shouldly calls including `ThrowAsync` from Code base `9b78712f6671d7ccb98bcf4a5ebea8f080d7cecd` to master gives V-21 37 → 39 and V-8 35 → 30. Counts alone cannot establish assertion parity.
- **CP-3/4 and Mutation.** Neither reuse class landed. CP-4 passed 6/6 at `7a941c296abb374d93c8663a40d1a5fa4dbeee90`. Reset and order isolation, assertion and receipt parity, the two-second minimum margin, Windows qualification and named failures with restored passes for 37 inherited and eight fixture controls remain outstanding. The old PowerShell worker rows describe a path V-8 no longer uses.

## Not done, noted

Limit the speedup to repeated landing-test work, preserving all 42 cases and the existing in-process checkpoint path.
