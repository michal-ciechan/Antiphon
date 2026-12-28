# CARD-1375 real producer capture provenance

Captured 2026-12-28 on Linux (the antiphon-linux-tests Docker image, .NET 9 runtime), on TUnit 1.95.10 /
Microsoft.Testing.Platform 2.5.3. The first capture (2026-10-20, TUnit 1.44.0 / MTP 2.2.2) is in git history; readers
accept only the pinned pair, so its records are read with the release tools of their own checkout.
These are curated parser inputs, not whole run logs.
The selected bytes (base64, length and SHA-256 per range) are the `c1375` entries of `d13-diagnostic-records.json`;
core-golden/diagnosticInputs.json holds the same Record ranges (c1375Records) and the Timeout headers (header).
Raw diagnostics, TRX and receipts are kept out of git, under `.antiphon/c1375-evidence/`.
Encoding: native UTF-8; selected diagnostic lines preserve LF, including final LF.
TRX selects exact Results and TestDefinitions sections; the harness adds only an XML root.
No newline variants, path substitutions, reconstructed state strings or reflection.

Since MTP 2.4, `--report-trx` runs the tests in a child process under a test-host controller. Each probe wrote two
.diag files; the ranges come from the test host's (its logged command line carries `--internal-testhostcontroller-pid`).

Probe source: tree `e935bcc25088539d0194869893183992b13596ed` (scripts/fixtures/nightly/c1375-probe), built and captured in one snapshot commit of the
repository tree (`572379204d4bba4825d33359f7d0ea7492531922` in the container; the capture records it as both build and capture source).
Packages: TUnit 1.95.10, Microsoft.Testing.Platform 2.5.3.
Assembly versions: TUnit.Core and TUnit.Engine 1.95.10.0; Microsoft.Testing.Platform 2.5.3.0.
Native MTP header commit: `00:00 Microsoft.Testing.Platform.Builder.TestApplication INFORMATION Version: 2.5.3`.

Build and capture commands (in the snapshot, repository root):
```sh
dotnet build scripts/fixtures/nightly/c1375-probe/Probe.csproj --property:UseAppHost=false --nologo -nodeReuse:false -p:UseSharedCompilation=false
dotnet build scripts/lib/Antiphon.Scripts -nodeReuse:false -p:UseSharedCompilation=false
dotnet run --project scripts/lib/Antiphon.Scripts --no-build -- nightly-probe-capture --probe-directory scripts/fixtures/nightly/c1375-probe --results-directory .antiphon/c1375-evidence/<fresh> --probe-build-source-sha <snapshot-sha>
```

## Timeout

Trigger: a real elapsed `[Timeout(100)]` on a token-aware five-second delay, with `--detailed-stacktrace`.
On 1.95 the state property carries the TimeoutException with TUnit's timeout diagnostics ("--- Task Status ---",
"--- Thread Pool ---", "--- Timeout Handler Stack Trace ---") after the message; the explanation is unchanged.

Literal argv (JSON array, passed without shell expansion):
```json
[
  "dotnet",
  "exec",
  "/src/scripts/fixtures/nightly/c1375-probe/bin/Debug/net9.0/Probe.dll",
  "--treenode-filter",
  "/*/*/C1375Producer*/TimeoutProbe*",
  "--detailed-stacktrace",
  "--report-trx",
  "--results-directory",
  "/work/c1375/producer-195/TimeoutProbe",
  "--diagnostic",
  "--diagnostic-output-directory",
  "/work/c1375/producer-195/TimeoutProbe/diag"
]
```

Native results: one Failed result, zero passed/skipped; exit 2.
TRX summary: total=1, executed=0, timeout=1, failed=0. Duration 00:00:00.1528943.
Supervisor execution 1108 ms; cleanup 1 ms; root joined, one descendant (the test host under the test-host controller, pid 449) joined.
Built DLL SHA-256: `10221ebe627a638fe9d59d9033a43699b98fae3bd739495d9c57f04e73e745a6`.

Raw files (the test host's .diag; the controller's .diag beside it has no records):

| Path | Bytes | SHA-256 |
|---|---:|---|
| `.antiphon/c1375-evidence/producer-195/TimeoutProbe/diag/Probe_net9.0_x64_261228062009325.diag` | 15699 | `349b69bdfb99bab2f2bf16417bf3341c61d375e6273f8def727831553a3c51ac` |
| `.antiphon/c1375-evidence/producer-195/TimeoutProbe/Probe_net9.0_x64.trx` | 6418 | `e46887f84dc920d019b5bc8066f2d1198dfa00410a8703358ab893074abc7f44` |

Selected byte ranges (zero-based offsets in the named raw file):

| Part | Source | Offset | Bytes | SHA-256 |
|---|---|---:|---:|---|
| MtpHeader | diagnostic | 0 | 153 | `8ac0b3a21868be1cdf84816a05f180d3d90662793e4836561451370cd3fb76c8` |
| TunitHeader | diagnostic | 4802 | 252 | `b07045d87edc643760da1faf069f128013b5953d80b94d5cfbc93da99dbd1dd2` |
| Record | diagnostic | 6470 | 8082 | `cfcba859ae8358e940a92f7418ed8a16a80119b79262b568df6ce4db9a916d16` |
| Results | TRX | 548 | 4018 | `71e36aad500ff8c624ad307e05c81e4a41c1c6f56b3203ee6c387f7045a995e6` |
| Definitions | TRX | 4569 | 485 | `7a89105d1a338cb23c00718caf285a25f892c78f3ab36b34b6c6c7772333ae66` |

## Cancelled

Trigger: local CTS cancellation awaited and caught, followed by public `Execution.OverrideResult(TestState.Cancelled, "CARD-1375 controlled cancellation")` and normal return. This does not establish automatic classification of external cancellation.

Literal argv (JSON array, passed without shell expansion):
```json
[
  "dotnet",
  "exec",
  "/src/scripts/fixtures/nightly/c1375-probe/bin/Debug/net9.0/Probe.dll",
  "--treenode-filter",
  "/*/*/C1375Producer*/CancelledProbe*",
  "--detailed-stacktrace",
  "--report-trx",
  "--results-directory",
  "/work/c1375/producer-195/CancelledProbe",
  "--diagnostic",
  "--diagnostic-output-directory",
  "/work/c1375/producer-195/CancelledProbe/diag"
]
```

Native results: one Failed result, zero passed/skipped; exit 2.
TRX summary: total=1, executed=1, timeout=0, failed=1. Duration 00:00:00.0015964.
Supervisor execution 769 ms; cleanup 0 ms; root joined, one descendant (the test host under the test-host controller, pid 497) joined.
Built DLL SHA-256: `10221ebe627a638fe9d59d9033a43699b98fae3bd739495d9c57f04e73e745a6`.

Raw files (the test host's .diag; the controller's .diag beside it has no records):

| Path | Bytes | SHA-256 |
|---|---:|---|
| `.antiphon/c1375-evidence/producer-195/CancelledProbe/diag/Probe_net9.0_x64_261228062010564.diag` | 8723 | `4cec93addf0a8fbd94bb68a42ddf800c044d9bd25927d884b19d97d05ec67298` |
| `.antiphon/c1375-evidence/producer-195/CancelledProbe/Probe_net9.0_x64.trx` | 2897 | `6ac8f583e414b9c678fa9823649e050bfad278ba7505f061d93f2dbd6c9d95f0` |

Selected byte ranges (zero-based offsets in the named raw file):

| Part | Source | Offset | Bytes | SHA-256 |
|---|---|---:|---:|---|
| MtpHeader | diagnostic | 0 | 153 | `5afeb28edb02395202b9f15c25ef0f152a4343e2030d9fafc72b775d55542708` |
| TunitHeader | diagnostic | 4808 | 252 | `c488725ced510243ddabd510e7731220b22e162e6b4285096755fa6435c8dae3` |
| Record | diagnostic | 6413 | 1159 | `d26c47ddecffa6dad2fc8049fe0d21c45ed592a8fd894cfc703f1d5b41ce2e92` |
| Results | TRX | 548 | 493 | `b95e1ffc94b8e1589060203024c14c23ca57bd0020cd303594f596f21a702a31` |
| Definitions | TRX | 1044 | 489 | `009bd8978ad51a1d4fccc2d348c5a3fe5c098274cfbe5cd1b91b018b02c57705` |
