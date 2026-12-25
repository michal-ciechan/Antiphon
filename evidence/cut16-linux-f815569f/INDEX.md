# rc/2026-12-23 attempt 16, Linux part (task f815569f)

Pin 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0, base 48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff, host server2 (24 cores), TUNIT_MAX_PARALLEL_TESTS=8.
Plan: feat/card-task-f815569f-plan, plan commit 324752ebcee7959967b91779011f3463c6104795 (tip 9dbe0b99a0e9cb88d82fcc258734eef554db79ea).
59 rows (main 19, other 40, 24 projects); rows.tsv e5abbd4587835e347b69032f4de8ee667eb28d9b6f232ba16c3abbbc2812eedf; manifest-rows.tsv c8c79efb09055ed03fb0e33b9b93eb08fb756afdd8c731c70a1982ec81f5cec1; expected skips 68 b51f0fa05e88400d1015140800ec08be0d623544c482f9ad4e030f366ff7e6de; cut.yaml sha256 f95c9c3611554f3c4e9407e07657a99ca2da10b37f94901a537f698778d16154.

Verdict: RED. Preflight GREEN (run 20261225-095946-2697). Main group run 20261225-101458-da4d RED exit 5 (15 green, 4 red), 43m54s. Other group run 20261225-111410-eef0 RED exit 1 (38 green, 2 red), 37m04s.
Reruns (whole row, alone, strict): rr1 20261225-115455-e293 NightlyTestsParity roster-miss again; rr2 20261225-115659-eb27 invariants-tests GREEN; rr3 20261225-120256-4173 tests.invariants GREEN; rr4 20261225-120547-68fb contracts RED (different test); rr5 20261225-120920-7e83 LandNonCodeSkip GREEN; rr6 20261225-121534-0315 merge-subset-tests GREEN.

Contents: ROWS.md (all 59 rows), FAILURES.md (verbatim failure evidence), validation/required-checks.txt (named mandatory checks), validation/validate-*.txt, plan/, discovery/ (inventories, case lists, build and list logs; Antiphon.Tests raw diag omitted, 27.3 MB > 25 MiB, sha in diag-sha256.txt), runs/<name>-<run>/ (reports, project reports, rows console/TRX/html), logs/ (group logs with CHECKPOINT lines, load-*.tsv.txt one sample per minute, build-logs/).
