# CARD-2900 · Aspire, KubernetesClient and MessagePack still have known vulnerabilities

**Confirmed on 2026-12-31.** The standard restore checks direct dependencies in 193 of the 194 solution projects. The other project targets .NET 10. Full auditing exposed **128 additional warnings** at the same commit. The two JSON dependencies account for 100 of the 131 total warnings and reach the shipped applications. Aspire accounts for the other 31 in the desktop host and its test project.

The [advisory table and runtime evidence](2026-12-31-package-advisories.md) identify every package, patched release, dependency path and project group. This record gives the comparison, project census and limits of the evidence.

## What reproduced

Antiphon board, CARD-2900, read with `scripts/antiphon card get CARD-2900 --board Antiphon`. Source and initial `origin/master` were `98793e6cbd43fbb56008e0aa6705c9df250adeec`. Linux x64, SDK 10.0.405 under `global.json:2-5`. The [NuGet index](https://api.nuget.org/v3/vulnerabilities/index.json) returned the [base dated December 30 at 09:35 UTC](https://api.nuget.org/v3-vulnerabilities/2026.12.30.09.35.52/vulnerability.base.json) and [delta dated December 31 at 03:35 UTC](https://api.nuget.org/v3-vulnerabilities/2026.12.30.09.35.52/2026.12.31.03.35.58/vulnerability.update.json). The results describe that feed snapshot.

Each row below used a separate foreground `scripts/antiphon build-slot` lease. Each restore exited 0. Columns count project/package/advisory warnings, so the same advisory on two packages contributes twice. The project count is the union of affected projects in that run.

| Restore of Antiphon.sln | Restored | Affected | NU1902 moderate | NU1903 high | NU1904 critical | Distinct advisories |
|---|---:|---:|---:|---:|---:|---:|
| SDK defaults | 194 | 2 | 0 | 2 | 1 | 2 |
| Explicit true, all, low, fresh HTTP | 194 | 84 | 22 | 108 | 1 | 18 |
| Windows package conditions on Linux, all | 194 | 84 | 22 | 108 | 2 | 18 |
| Native Linux repeat, only mode changed from defaults, fresh HTTP | 194 | 84 | 22 | 108 | 1 | 18 |

No NU1900, NU1901, NU1905, NU1603 or NU1605 in these four online runs. The Windows row is a package evaluation only. It selected `Aspire.Dashboard.Sdk.win-x64/9.3.0` and `Aspire.Hosting.Orchestration.win-x64/9.3.0` in both projects, implicitly in AppHost and explicitly in Tests.Scripts. It provides no native startup evidence.

### Reproduction

The commands are shown with the native repeat last. Each restore rewrites the local assets, so count each result before moving on.

```sh
scripts/antiphon build-slot --label card-2900-all -- dotnet restore Antiphon.sln --force-evaluate --no-http-cache -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low -v:minimal
scripts/antiphon build-slot --label card-2900-default -- dotnet restore Antiphon.sln --force-evaluate -v:minimal
scripts/antiphon build-slot --label card-2900-win-refs -- dotnet restore Antiphon.sln --force-evaluate -p:NuGetAuditMode=all -p:OS=Windows_NT -p:NETCoreSdkRuntimeIdentifier=win-x64 -v:minimal
scripts/antiphon build-slot --label card-2900-confirm -- dotnet restore Antiphon.sln --force-evaluate --no-http-cache -p:NuGetAuditMode=all -v:minimal
```

Selected transcript lines from the first and last runs, with identical warnings grouped by count and the checkout prefix removed.

```text
BUILD SLOT granted lease=192fae9f-a692-407d-85e7-023e6df62f82 waited=0s maxcpucount=6
BUILD SLOT released lease=192fae9f-a692-407d-85e7-023e6df62f82 held=18s
78 NU1903: Package 'Newtonsoft.Json' 11.0.1 has a known high severity vulnerability, https://github.com/advisories/GHSA-5crp-9r3c-p9vr
10 NU1903: Package 'System.Text.Json' 10.0.13 has a known high severity vulnerability, https://github.com/advisories/GHSA-jhxf-6qff-p2jg
1 NU1904: Package 'Aspire.Dashboard.Sdk.linux-x64' 9.3.0 has a known critical severity vulnerability, https://github.com/advisories/GHSA-4g86-54fm-h9h8
2 NU1902: Package 'KubernetesClient' 16.0.7 has a known moderate severity vulnerability, https://github.com/advisories/GHSA-w7r3-mgwf-4mqq
2 NU1903: Package 'MessagePack' 2.5.192 has a known high severity vulnerability, https://github.com/advisories/GHSA-vh6j-jc39-fggf
Restored projects 194
BUILD SLOT granted lease=f25bb864-8b49-4939-81c6-96d2dd0cd551 waited=0s maxcpucount=6
BUILD SLOT released lease=f25bb864-8b49-4939-81c6-96d2dd0cd551 held=27s
Restored projects 194
```

I mapped each `.csproj` in `Antiphon.sln:6-406` to its sibling `obj/project.assets.json`. The mode comes from `project.restore.restoreAuditProperties`, the version and incoming edges from `targets`, and the warnings from `logs`. The following read-only summary reproduces the counts from those files without picking up CLI bootstrap caches or projects outside the solution.

```sh
node <<'JS'
const fs = require('node:fs'), path = require('node:path')
const rows = [...fs.readFileSync('Antiphon.sln', 'utf8').matchAll(/"([^"]+\.csproj)"/g)].map(([, p]) => {
  const dir = path.dirname(p.replaceAll('\\', '/'))
  const a = JSON.parse(fs.readFileSync(path.join(dir, 'obj/project.assets.json')))
  const warnings = (a.logs || []).filter(w => /^NU190[1-4]$/.test(w.code))
  return { project: a.project.restore.projectName, mode: a.project.restore.restoreAuditProperties.auditMode, warnings }
})
const all = rows.flatMap(r => r.warnings)
const counts = xs => xs.reduce((m, k) => ({ ...m, [k]: (m[k] || 0) + 1 }), {})
console.log(rows.length, counts(rows.map(r => r.mode)), rows.filter(r => r.warnings.length).length,
  counts(all.map(w => w.code)), new Set(all.map(w => w.message.split('/').pop())).size)
for (const r of rows.filter(r => r.warnings.length))
  console.log(r.project, [...new Set(r.warnings.map(w => w.libraryId))].join(', '))
JS
```

Linux repeat warning locations in the generated files, relative to each project directory, were `server/obj/project.assets.json:9838-9858`, `src/Antiphon.SessionRunner/obj/project.assets.json:2484-2494`, `Antiphon.AppHost/obj/project.assets.json:3689-3839` and `tests/Antiphon.Tests.Scripts/obj/project.assets.json:8467-8607`. Generated files stay ignored. Line numbers can move between hosts.

## Which projects account for 84

Names below omit the common `Antiphon.` prefix. Rows are disjoint. The first two rows together are the 78 Newtonsoft.Json projects. The first, third and fourth together are the 11 System.Text.Json projects.

| Projects | Count | Packages with warnings |
|---|---:|---|
| Server, ChannelOutbound.Probe, HostLoad.Probe, WorktreeKillLoop.Probe, DockerStack.Fixture, Tests.Support, Tests.Support.Web | 7 | Newtonsoft.Json 11.0.1 and System.Text.Json 10.0.13 |
| The 71 tests listed below | 71 | Newtonsoft.Json 11.0.1 |
| Review.Extensions.Mcp, SessionRunner.Codex, SessionRunner | 3 | System.Text.Json 10.0.13 |
| Server.Integrations | 1 | System.Text.Json 10.0.4 |
| AppHost, Tests.Scripts | 2 | Aspire.Hosting.AppHost, Aspire.Hosting, KubernetesClient, MessagePack. Dashboard in AppHost on Linux and in both with Windows conditions |

The 71 tests are `Agents.Codex.Tests`, `E2E`, `GitInProcess.Tests`, `LiveClaude.Tests`, `Migrations.Tests`, `Observability.Tests`, `Resilience.Tests`, `Tests`, `Tests.Tui` and these 62 `Antiphon.Server.<name>.Tests` projects.

```text
AgentInstructions  AgentTui             ApiKeys             ApiSettings
Attention          Boot                 BootWatch           Byoa
CapacityAdmission  CapacityRecovery     CardFiles           Cards
Channels           ContextCompaction    DataRetention       DesktopLegacyRelease
DispatchBase       DispatchConcurrency  DispatchPipeline    Distillation
Expectations       HeldEvents           Herdr               HostLoad
Hosting            InstructionBundles   LandCleanup         LandDelivery
LandProtocol       LandPublication      Notifications       Orchestrator
OutboundDelivery   PhoneHome            PostLandMutation    Projects
Quotas             ReceiptScan          RemoteControl       ReviewEvidence
ReviewWeb          Routing              RunnerCapacity      RunnerSettlement
SessionQueue       Sessions             Settings            Specialists
StackContracts     StandingSessions     Supervision         TaskChecks
TaskCommits        TaskCreate           TaskParking         TaskProgress
TaskReply          TeamHome             TrackerSync         Workflows
WorkspacePaths     WorktreeCleanup
```

All 71 resolve TUnit 1.95.10, whose [dependency on System.Text.Json 10.0.16](https://www.nuget.org/packages/TUnit/1.95.10#dependencies-body-tab) raises that version above both affected server floors. A test project's graph alone therefore misses the server's System.Text.Json warnings. All 77 downstream Newtonsoft.Json graphs include Server. The six directly referencing probes, fixture and support libraries are in their respective project files at lines 15, 6, 7, 12, 12 and 9 in the first row's order after Server.

### Why the card says about 83

The CARD-2860 [verification record](../superpowers/plans/2026-12-30-card-2860-dependency-verification.md#final-scope-after-review-1) names 193 projects. The stored V-1 report retrieved with `scripts/antiphon delegate status 45e467c2` says “Affected projects fell from 131 to 83 of 193.” It also names both JSON packages among the remaining findings. That 131 was an earlier **project** count. This investigation's 131 is a **warning** count.

Commit `6fd483c0e75f28d8036a07f825037765f1f6995e` added the 194th project at `Antiphon.sln:358`. Its parent contains 193 projects. `tests/Antiphon.Server.TaskReply.Tests/Antiphon.Server.TaskReply.Tests.csproj:13-18` takes both support projects and recorded one Newtonsoft.Json warning here. Removing that one row from the current census gives 83 of 193. The previous report does not enumerate all 83 names, so the historical membership comparison remains an inference.

### Projects outside the solution

Four additional tracked projects were restored individually under separate slots with `--force-evaluate -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low`. The two nightly probe projects in `scripts/fixtures/nightly/{c1375-probe,c487-probe}` and `tools/Antiphon.NativeLinuxMigrationAudit` had zero warnings. `docs/investigations/evidence/card-0462/Reproduce.csproj:13` references SessionRunner and recorded both System.Text.Json 10.0.13 warnings in its own assets at lines 2737 and 2747. Across all 198 tracked project files that makes **85 projects, 133 warnings and the same 18 advisories**.

## Why the default hides the runtime packages

The local SDK's `NuGet.targets:73-82` and [NuGet Audit defaults](https://learn.microsoft.com/en-us/nuget/concepts/auditing-packages#configuring-nuget-audit) agree. All 194 had auditing enabled at level low. The 192 net9.0 projects and `src/Antiphon.Analyzers/Antiphon.Analyzers.csproj:12` (netstandard2.0) defaulted to direct. Only `tools/Antiphon.LandGraphAudit/Antiphon.LandGraphAudit.csproj:12` (net10.0) defaulted to all. `Directory.Build.props:14-65` has no audit override. The three default warnings were AppHost and Tests.Scripts on Aspire.Hosting.AppHost plus the SDK-injected Linux Dashboard in AppHost.

The repeat shows that the single restore property `NuGetAuditMode=all` suffices for transitive reporting with this SDK. It acts during restore, including an ordinary build's implicit restore. A build using `--no-restore` cannot refresh the feed. The repo also has a separate constraint. `tools/Antiphon.LandGraphAudit.Core/LandGraphPrecheck.cs:221-236,1560-1564,1636-1646,2093` refuses unlisted properties in tracked definitions, including `NuGetAuditMode`, `NuGetAudit` and `WarningsNotAsErrors`. A manifest refresh alone cannot admit them. Its response-file grammar at lines 2030-2053 also excludes property switches. The command-line measurement did not change those files.

### Offline evidence

Both runs used a populated package cache. The first selected that local folder as the sole source. The second used the reserved invalid domain to distinguish failure to read an audit service from a local source with no advisory database.

```sh
scripts/antiphon build-slot --label card-2900-offline -- dotnet restore Antiphon.sln --force-evaluate --source "$(jq -r '.packageFolders|keys[0]' server/obj/project.assets.json)" --no-http-cache -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low -v:minimal
scripts/antiphon build-slot --label card-2900-no-feed -- dotnet restore src/Antiphon.Review.Extensions.Mcp/Antiphon.Review.Extensions.Mcp.csproj --force-evaluate --no-http-cache --source https://nuget.invalid/v3/index.json -p:NuGetAuditMode=all -v:minimal
```

| Lease | Observed result |
|---|---|
| `b7839b7a-482e-49e4-9034-22bc8864e0de` | 194 restored, all 194 reported mode all, only file sources, zero warnings. The same versions produced 131 warnings online. |
| `77fb3112-194d-42d5-8b28-e13ff9e3ea11` | 9 restored, 9 NU1900 warnings, exit 0. Transcript grouping follows. |

```text
9 NU1900: Error occurred while getting package vulnerability data: Unable to load the service index for source https://nuget.invalid/v3/index.json.
Restored projects 9
```

All 194 normal restore records named only NU1605 under `warnAsError`. [NuGet's audit-source behavior](https://learn.microsoft.com/en-us/nuget/concepts/auditing-packages#audit-sources) explains the silent local case. Without explicit audit sources it falls back to package sources and suppresses NU1905. NU1900 signals a failed read. Neither observation establishes an advisory-free graph. Explicit offline exceptions already exist in `scripts/c590-remote.sh:3139` and `docker/session-runner-grok/verify-codex-image.sh:262`. These runs establish warm-cache restore behavior only. They do not establish cold-cache package availability or fresh audit coverage without a feed.

## Remaining uncertainty

Restore proves package selection and the visibility gap. The [runtime analysis](2026-12-31-package-advisories.md#runtime-boundaries) uses Release assets and code references. No delivered image, live desktop, upgraded graph, browser behavior or Windows process tree was measured. Compatibility conclusions come from source and package manifests. A successful upgrade remains unverified. No implementation or configuration changed.
