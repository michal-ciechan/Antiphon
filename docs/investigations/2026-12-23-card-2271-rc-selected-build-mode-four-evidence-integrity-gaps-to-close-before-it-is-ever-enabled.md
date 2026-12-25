# CARD-2271 — RC selected build mode, four evidence-integrity gaps

**Confirmed on master `93e2e745aed1ba5e036fe4f31998ed21f9182329`. Keep open for Plan.** Incomplete metadata can yield a passing chunk without native evidence. Two Windows audits still launch an adjacent apphost. The other two scenarios require changes during an owned run.

Antiphon card `3600d3e8-da64-486c-97c5-d76f069084a3` has one revision (dispatch) and no closing verdict. Stored Review `1b358431-d851-4a1d-89a0-9c7885d8ba44` reported all four after 7/7 CP-1 passes on `8ebb9635f97d1d756fa80d54b2a9c2c1e37411c7`. The planner is unchanged. CARD-2282 covered launcher options. CARD-2607 tightened release credit downstream.

## 1. Required suite omitted before validation

Linux PowerShell probes under `scripts/antiphon build-slot` loaded the checkout CLI's `Antiphon.Nightly.dll` (launcher `9c996cd66acf6b51b5ff61d6`). In temporary copies of the solution, 64 test project files and policy, I varied only `server-git.assembly` and its Debug build mapping (`tests/test-execution-policy.json:136,2405–2410`, `Antiphon.sln:1061`), recomputing the policy hash with `ExecutionPolicy.HashOf`. Both policies passed the project census and `ReleaseAuthority.PolicyFromBytes` with 54 required suites.

| Assembly | Mapping | Selected Impact planner result |
| --- | --- | --- |
| Present | Enabled | 52 roots, `rc-preparation.slnf` |
| Present | Disabled | `unresolved-solution-root:server-git` |
| Missing | Enabled or disabled | 51 roots, `Antiphon.sln`, `unresolved-preparation-suite:server-git` |

Under `scripts/lib/Antiphon.Nightly/`, `NightlyTestsPlan.cs:156,568–577` uses project plus assembly or six legacy IDs. Removing each required assembly separately in memory produced 6 refusals and 46 fallbacks (45 native-dotnet and E2E). Only classified roots reach mapping and host validation (`RcPrerequisiteBuild.cs:61–80,96–109,136–156`).

With the mapping disabled and assembly omitted, `BindHosts` accepted the other 51 sets of nonempty fixture files. I passed only `server-git` to `NightlyDispatch.RunImpact` with `Whole=true` and inert EXE and DLL files side by side. A `DelegateLauncher` supplied a fresh log and exit 0 without starting a test host. Lease `aac60a91-aea7-46b5-bac4-ff7ca8ee7f45` recorded this output.

```text
binding count=51 server-git=False
dispatch=Antiphon.Server.Git.Tests.exe rows=1 chunk=all result=pass testsPassed=True coverageComplete=True reasons=0 trx=False discovery=False
```

`IsNative=false` skips discovery and the planned manifest. Execution falls back to the label, prefers the EXE and skips the native verdict (`NightlySuiteRunner.cs:249–251,301–321,370`, `NightlyTestsPlan.cs:620–632`, `NightlyChunkRunner.cs:558–563,620–638,674–700`). **Release credit remains separate.** Missing manifest or discovery blocks Impact admission (`RcImpactCredit.cs:270–272,370–383`, `NightlyRun.cs:676–692`).

## 2. Windows child identity

In `tests/Antiphon.Tests/Scripts/`, `C1008PlatformContractTests.cs:104–144,154–176` and `WindowsUnitPlatformAdmissionTests.cs:352–400` start `Antiphon.Tests.exe` but record the parent DLL hash and module ID in `child.json`. The newer build stamp lists DLL paths, lengths and timestamps (`tools/Antiphon.Checkpoints/Evidence/SourceRunGuard.cs:157–175`). Sync retains `bin/` (`NightlyRun.cs:473–478`). A stale apphost could survive sync. Which assembly a Windows child actually loaded remains unverified.

## 3–4. Changes after admission

* **Outputs.** The bound host holds paths and argv (`NightlyTestsPlan.cs:109–118`). The recorder matched the unchanged fixture DLL, `.deps.json` and `.runtimeconfig.json` to its build record. Changing each file separately returned `unproven` with `output-not-joined` in 3/3 cases. The non-strict recorder warns and execution continues (`NightlyTests.cs:340`, `RcRunEvidence.cs:97–103,354–376`, `RcRunEvidenceRecorder.cs:79–90`, `NightlyChunkRunner.cs:587–603`).
* **Source.** The hidden-index proof precedes discovery and chunk entry. Cleanup and summary publication omit it (`RcPrerequisiteBuild.cs:36–53`, `NightlyTests.cs:635–665,822–845`, `NightlyChunkRunner.cs:612–624`). Later credit checks HEAD and ordinary status (`RcImpactCredit.cs:161–169`). A discovery-only run was not reproduced. Required client and scripts retain their chunks even for an empty class selection (`RcImpactSelection.cs:212–218`).

No supported writer causing either change was established. Outside writes are unsupported under [CARD-2590](../project-context.md#L19). These are risk notes.

## Verification and activation

| Existing row in `tests/Antiphon.Tests` | Evidence boundary |
| --- | --- |
| `/*/Antiphon.Tests.Scripts/NightlyPrerequisiteTests/*` | Mappings, initial hidden flags and outer DLL launches. The fixture uses legacy native IDs (lines 26–72, 153, 218–231). |
| `/*/Antiphon.Tests.Scripts/C1008PlatformContractTests/C1050_Windows_remote_outcomes_are_exact` | Windows remote audit, child argv, DLL identity and raw TRX. |
| `/*/Antiphon.Tests.Scripts/C1008PlatformContractTests/C1050_Windows_rolling_outcomes_are_exact` | Windows rolling audit, same evidence. |
| `/*/Antiphon.Tests.Scripts/WindowsUnitPlatformAdmissionTests/C1210_Windows_linux_only_outcomes_are_exact` | Windows skip roster audit, same evidence. |

No TUnit or Windows qualification ran here. Keep the default `clean` scope (`RcPrerequisiteBuild.cs:29–33`) pending resolution and [same-pin Windows acceptance](../release-gates.md#L227). The clean and selected Impact comparison still needs identical suite and carry inputs, detached flag, argv, long and spaced filter paths, MSBuild closure, staged helpers, hosts, companions, discovery UIDs and dispatch entries. The next qualification stages its CLI (`QualificationSupervisor.cs:515–545`). No server restart or runner rollout is needed.

## Not done, noted

Refuse incomplete native metadata before either selected build target and have both Windows audits launch and record `dotnet exec` with the bound DLL.
