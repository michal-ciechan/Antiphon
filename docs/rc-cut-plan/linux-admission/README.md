# Linux CARD-2368 admission packs

Reusable inputs for the Linux evidence that rc Impact admission reads under
`candidates\<candidate-id>\linux` on the desktop. Those rules are in
[release-gates.md](../../release-gates.md) ("Stage CARD-2368 evidence"). The gate
that checks them is `RcImpactCredit.Linux` in
`scripts/lib/Antiphon.Nightly/RcImpactCredit.cs`.

The authoritative row list is `RcImpactCredit.Companion()`. The row list in the
"Linux workspace slot layout and custody" section of release-gates.md still
names methods retired on 2026-12-21 (commit 936a8d126b) and the dropped msbuild
fallback evaluation. Do not use that list.

| File | Purpose |
| --- | --- |
| `plan-antiphon-tests.md` | One build, 4 rows: three C2368 witnesses and the C495 MVC smoke |
| `plan-sessionrunner-tests.md` | One build, 4 rows: the reset/rehome class filter and three single-method custody rows |
| `discovery.js` | Writes `discovery.json` (`sha`, sorted `cases`). Its case naming follows the gate's `Companion()` and `Case()` |

## Run at a pin

Run on a native Linux task worktree whose HEAD is the candidate SHA and whose
worktree is clean. The holder observer must be at
`/usr/local/lib/antiphon-workspace-holder-probe`. Run the two packs one after
the other. Never commit while a run is in flight: a commit moves HEAD off the pin.

```sh
export TUNIT_MAX_PARALLEL_TESTS=8
SHA=$(git rev-parse HEAD)
scripts/antiphon checkpoints start --plan docs/rc-cut-plan/linux-admission/plan-antiphon-tests.md --expected-source-sha "$SHA" --strict-source
scripts/antiphon checkpoints wait <run-id>      # repeat on exit 75; never pipe start/wait into tail
scripts/antiphon checkpoints validate --evidence .antiphon/checkpoints/<run-id>/report.json --expected-source-sha "$SHA" --verify-pack
# then the same three commands for plan-sessionrunner-tests.md
```

Each checkpoint row takes its own build slot.

## Staged layout

```text
linux/
  holder.json                         {"sha": <pin>, "path": "/usr/local/lib/antiphon-workspace-holder-probe", "sha256": <sha256 of the probe>}
  Antiphon.Tests/
    discovery.json                    node discovery.js . <pin> Antiphon.Tests
    <run-id>/                         the run folder exactly as written (report.json, rows/CP-n/run.trx, ...)
  Antiphon.SessionRunner.Tests/
    discovery.json                    node discovery.js . <pin> Antiphon.SessionRunner.Tests
    <run-id>/
```

Each project folder must contain exactly one pack directory. Keep the original
Linux paths inside `report.json`.

Before staging, check that the cases in `discovery.json` equal the cases in the
pack's TRX files. At 2568fee814 they did: 87 SessionRunner cases (84 reset/rehome,
48 Reset and 36 Rehome, plus 3 single-method rows) and 4 Antiphon.Tests cases.

Warm build times on server2 at that pin: about 623 s for Antiphon.Tests and
88 s for SessionRunner.Tests.
