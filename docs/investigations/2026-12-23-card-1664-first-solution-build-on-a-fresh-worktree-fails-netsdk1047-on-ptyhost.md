# CARD-1664 — First solution build on a fresh worktree fails NETSDK1047 on PtyHost

**Confirmed on 2026-12-23.** In the warm solution build, Antiphon.Herdr.Tests restored PtyHost without a runtime identifier (RID) while Antiphon.SessionRunner.Tests was building it for `linux-x64`. Herdr replaced `src/Antiphon.PtyHost/obj/project.assets.json` between the child's up-to-date restore and its dependency file generation. The child then needed the missing `net9.0/linux-x64` target. A controlled replay in separate processes reproduced both errors at the original file and line numbers.

The overlap was a **write during a build**. There is no evidence of two simultaneous writes. The earlier Antiphon.PtyHost.Tests child supplied both targets. SessionRunner's child reused them. Its `-m:1` applies inside that child only.

## Incident reconstruction

Antiphon board card `a17e86d4-a14e-4b0a-a399-524a8cd894bf`, revisions 13–15, records the November close and December reopen. Merge task `9e39158b`, server2 session `68c521e4-675d-4aea-b3c3-3a8716122a0e`, ran at `9d4985d6c6457bbe5735435ec4b3959695e7a53f`. Transcript entries 138 and 154 give the command, six-node grant and exit 1. Entry 147 identifies the session's terminal log `call-9bdf64ce-4337-4e00-9b32-dd00c3fb3a59-48.log`. The log retains the details truncated in entry 154.

| Log lines | Evidence from `dotnet build Antiphon.sln -p:UseAppHost=false --nologo`, lease `d7bb9a16` |
| --- | --- |
| 10, 55, 214 | The solution's initial restore and ordinary PtyHost build completed before the copy steps. |
| 309–332 | PtyHost.Tests restored the four projects and built its native copy successfully. |
| 736–747 | SessionRunner.Tests started its child. “All projects are up-to-date for restore.” Three dependencies built into its `ptyhost-native/`. |
| 835–842 | Herdr.Tests finished compiling. NuGet restored the four projects, ending with PtyHost. The next line is NETSDK1047 in SessionRunner's child at `Microsoft.NET.Sdk.targets(308,5)`. |
| 844–852, 6894–6901 | The child repeats the same error in its summary and exits 1. `Antiphon.SessionRunner.Tests.csproj(93,5)` reports MSB3073. These account for all three outer errors in 8m55.08s. |
| 920–924, 1061–1068, 1087–1099, 3579–3584 | Herdr's copy finished. E2E, Agents.Codex.Tests and Antiphon.Tests reached their copies later. |

Transcript entries 169, 173 and 192 and terminal log `call-f098bd90-7e58-4384-9f38-d14e099781a6-58.log:5–6,16,33,44,50,73–78` show the same SHA and serial SessionRunner.Tests rebuild (`-m:1`, lease `b8e6b8c8`, 23.65s, 11 warnings, 0 errors). That command also excluded the sibling test projects. It cannot distinguish the effect of node count alone.

## Which projects share the file

All six non-Windows copy steps use `UseAppHost=true`. The solution includes them at `Antiphon.sln:10,12,44,50,200,202` and PtyHost itself at line 48. The following paths are relative to `tests/`.

| Consumer and project file lines | Native default output, Debug, net9.0 |
| --- | --- |
| `Antiphon.SessionRunner.Tests/Antiphon.SessionRunner.Tests.csproj:83–98` | `CopyOwnedPtyHostAppHostForHerdr` launches a child with `RuntimeIdentifier=linux-x64`, `SelfContained=false`, line 93. |
| `Antiphon.PtyHost.Tests/Antiphon.PtyHost.Tests.csproj:47–61` | `CopyOwnedPtyHostAppHost` launches the equivalent RID child, line 54. |
| `Antiphon.Herdr.Tests/Antiphon.Herdr.Tests.csproj:68`, `Antiphon.Agents.Codex.Tests/Antiphon.Agents.Codex.Tests.csproj:125`, `Antiphon.Tests/Antiphon.Tests.csproj:217` | Import `Shared/OwnedPtyHost.targets:4–15`. Its in-process `Restore` then `Build` supplies no RID. |
| `Antiphon.E2E/Antiphon.E2E.csproj:68–81` | Inline equivalent of the shared step, also without a RID. |

The distinct `OutDir` values separate final copies. Under SDK 10.0.405, `Current/Microsoft.Common.props:50–61` derives `MSBuildProjectExtensionsPath` from each project's `obj/`. `NuGet.targets:883–886` uses that path for restore. Under `Sdks/Microsoft.NET.Sdk/targets/`, `Microsoft.PackageDependencyResolution.targets:23–24` names the assets file there. `Microsoft.NET.Sdk.targets:272–282,308–311,323` passes that file, framework and RID to `GenerateDepsFile` in `GenerateBuildDependencyFile`. This is where the incident failed.

PtyHost references Agents.Pty and PtyHost.Protocol, which both reference SessionRunner.Contracts (`src/Antiphon.PtyHost/Antiphon.PtyHost.csproj:5,20–21`, `src/Antiphon.Agents.Pty/Antiphon.Agents.Pty.csproj:18`, `src/Antiphon.PtyHost.Protocol/Antiphon.PtyHost.Protocol.csproj:12`). Each of the four projects has its own assets file shared across invocations.

## Why November's change left this possible

On November 2, `359bd5d489c861c0936b477964c04dd80233fb13` changed **SessionRunner.Tests and PtyHost.Tests only**. Moving their RID builds to child processes prevented them from reusing the outer MSBuild node's cached, RID-less assets. The native commands still share the on-disk file. Code `ace48db2` and Review `d092ee10` explicitly recorded the remaining race with Antiphon.Tests and E2E. Four fresh solution builds missed it.

On December 17, `1e88172d7510b5ca93072714afab11764ed15e5e` moved the Antiphon.Tests step to the shared target and added Herdr and Agents.Codex as callers. Herdr is the first such caller in the failing log.

The separate `UseArtifactsOutput=true` branches differ. PtyHost.Tests line 56 uses a private `ptyhost-native/artifacts/` root. SessionRunner.Tests line 92 forwards the parent's `ArtifactsPath`. The incident took line 93. The four target bodies are pinned at `server/Application/Services/LandVerificationBuildGraph.pins.txt:4,21,25,37`.

## Measurements and replay

All eight probes ran on the assigned base `fe805c6a129af214bab5740658e2c8e273c50654`, SDK 10.0.405, native outputs, one foreground `scripts/antiphon build-slot` lease each, six nodes granted. The incident SHA has identical solution, project, props, targets and response files. It differs in application sources including `src/Antiphon.SessionRunner.Contracts/PhoneHomeFraming.cs`. No additional solution builds or test suites ran.

| Lease prefixes, in order | Observation |
| --- | --- |
| `deef4e9b`, `74d630e6`, `1358efd9` | Invoked the three real copy targets separately. All passed. PtyHost.Tests changed all four files from `net9.0` alone to both targets. SessionRunner.Tests reported up-to-date and preserved all four inodes and mtimes. Herdr returned all four to `net9.0` alone. PtyHost went from 21,224 to 25,667 to 21,224 bytes. |
| `679952f1`, `cba1cf7d`, `8a8b60f7` | First inserted Herdr's copy inside the RID build before dependency generation. With a fresh RID restore the file changed but the build passed. After warming via PtyHost.Tests, the same probe with an up-to-date restore failed at SDK line 308 and SessionRunner line 93. |
| `66028c7d`, `2a868805` | Warmed via PtyHost.Tests again, then ran the two copies on separate nodes with the ordering below. Same failure, child 10.56s, two warnings, one error printed twice, then MSB3073. |

The last replay's ignored `.antiphon/cee6f200/overlap.log:4–5,12–28,34–40` shows the RID child (PID 25459) and Herdr's PtyHost build (PID 25743) using the same absolute path. Selected output in order follows.

```text
All projects are up-to-date for restore.
PtyHost PID 25459 RID=linux-x64 /work/worktrees/ws-16-d12/src/Antiphon.PtyHost/obj/project.assets.json
["net9.0","net9.0/linux-x64"]
Herdr PID 25439
Restored /work/worktrees/ws-16-d12/src/Antiphon.PtyHost/Antiphon.PtyHost.csproj (in 494 ms).
PtyHost PID 25743 RID= /work/worktrees/ws-16-d12/src/Antiphon.PtyHost/obj/project.assets.json
["net9.0"]
Antiphon.PtyHost -> /work/worktrees/ws-16-d12/tests/Antiphon.Herdr.Tests/bin/Debug/net9.0/ptyhost-native/Antiphon.PtyHost.dll
["net9.0"]
```

### Reproduce the order on Linux

This diagnostic imports a timing hook for one invocation. It waits at the SDK target, runs the shipped Herdr copy, and reads the keys again before releasing the child. Only the real restores write assets. Use a fresh ignored directory for the two signals, a checkout path without spaces and a grant of at least two nodes.

```sh
set -e
export ANTIPHON_LINUX_COMPILER_POLICY=0
probe="$PWD/$(mktemp -d .antiphon/c1664.XXXXXXXX)/overlap.proj"
cat > "$probe" <<'XML'
<Project>
  <Target Name="Pair">
    <MSBuild BuildInParallel="true" Targets="Run1664"
      Projects="../../tests/Antiphon.SessionRunner.Tests/Antiphon.SessionRunner.Tests.csproj;../../tests/Antiphon.Herdr.Tests/Antiphon.Herdr.Tests.csproj" />
  </Target>
  <Target Name="Run1664" DependsOnTargets="Runner1664;Herdr1664" />
  <Target Name="Runner1664" Condition="'$(MSBuildProjectName)' == 'Antiphon.SessionRunner.Tests'">
    <CallTarget Targets="CopyOwnedPtyHostAppHostForHerdr" />
  </Target>
  <Target Name="Herdr1664" Condition="'$(MSBuildProjectName)' == 'Antiphon.Herdr.Tests'">
    <Exec Command="timeout 60 sh -c 'until test -f $(MSBuildThisFileDirectory)ready; do sleep .05; done'" />
    <Exec Command="echo Herdr PID $PPID" />
    <CallTarget Targets="CopyOwnedPtyHostAppHost" />
    <Touch Files="$(MSBuildThisFileDirectory)finished" AlwaysCreate="true" />
  </Target>
  <Target Name="Observe1664" BeforeTargets="GenerateBuildDependencyFile"
          Condition="'$(MSBuildProjectName)' == 'Antiphon.PtyHost' and '$(UseAppHost)' == 'true'">
    <Exec Command="echo PtyHost PID $PPID RID=$(RuntimeIdentifier) $(ProjectAssetsFile)" />
    <Exec Condition="'$(RuntimeIdentifier)' != ''" Command="jq -c '.targets | keys' $(ProjectAssetsFile)" />
    <Touch Condition="'$(RuntimeIdentifier)' != ''" Files="$(MSBuildThisFileDirectory)ready" AlwaysCreate="true" />
    <Exec Condition="'$(RuntimeIdentifier)' != ''" Command="timeout 60 sh -c 'until test -f $(MSBuildThisFileDirectory)finished; do sleep .05; done'" />
    <Exec Command="jq -c '.targets | keys' $(ProjectAssetsFile)" />
  </Target>
</Project>
XML
scripts/antiphon build-slot --label card-1664-prime -- dotnet msbuild \
  tests/Antiphon.PtyHost.Tests/Antiphon.PtyHost.Tests.csproj \
  -nologo -tl:off -v:minimal -p:UseAppHost=false -t:CopyOwnedPtyHostAppHost
CustomAfterMicrosoftCommonTargets="$probe" scripts/antiphon build-slot --label card-1664-overlap -- \
  dotnet msbuild "$probe" -nologo -tl:off -v:minimal -p:UseAppHost=false -t:Pair
```

## Remaining uncertainty

The original console log orders project messages without recording each filesystem operation. The replay shows that the observed ordering suffices to cause the failure. How often it arises naturally and why the fresh-restore probe survived the rewrite remain unknown. Only the native Linux path and this pair were replayed in parallel.

## Not done, noted

Give each of the two Linux RID children its own artifacts root in both output modes, following the existing PtyHost.Tests line 56 pattern.
