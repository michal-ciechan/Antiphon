# CARD-0274 — Validate Windows-only path settings

## Outcome

Confirmed on `origin/master` at `06ca3b740f6b5106dfd600a206f8d26e627baacc`. The server accepts forward-slash Windows paths for the managed worktree root, the zombie census log root, and both specialist working directories with Windows defaults. Those typed options already have startup validation. The registered checks ignore separators. CARD-1795 repaired the Linux E2E fixture's overrides. The production validators still accept the slash forms.

Next stage is Plan. The server and session runner have separate configuration bindings. The native Windows phone-home launcher supplies a forward-slash value for the runner's own log root, and its launch contract explicitly expects that spelling. Enforcing a blanket Windows rule across those bindings could prevent the supported runner from starting.

## Evidence

### Card and commit history

- The Antiphon board returned CARD-0274 (`af9fc7b1-d911-47fd-a8de-df1572a13d7b`) in Backlog. The card asks for a clear rejection at typed configuration binding or startup and coverage for both slash-form rejection and canonical backslash acceptance. `scripts/antiphon card history CARD-0274 --board Antiphon --json` returned two rows. Revision 1 (`1d13198e-387b-4ef3-acb8-3d3c1b4b0886`, 2026-09-02) records the priority migration. Revision 2 (`01a2193f-f9bd-7ae1-a0e7-eb51611d0f9e`, 2026-11-26) records the label sweep and retains that acceptance condition.
- CARD-0254 tracks the parent documentation work as Done and identifies CARD-0274 as its separate S4 follow-up. The accepted wording is in `docs/superpowers/plans/2026-08-31-card-0254-agents-md-size-optimization-plan.md:244` at `552132be9cd795970fc6fc3527b974e7712fc334`. The original operational warning entered the repository in `dbe39fa3e7496765af2edea826ae50ee8123689f`. `c52ffd358cc0b245e66fb05b0a261b02edd309b6` moved it to `docs/bootstrap.md:730`.
- CARD-1795's board record (`568e3847-7830-4faf-bc56-4456b1e9517a`, Done) reports that a Linux E2E boot inherited the Windows Check Interpreter path and created a directory with literal backslashes. The recorded failures were `output-ledger-mismatch` and then `MSB3552` on the next build. `9f009f299fb524ab241d4be8d82b66ab1b39e505` added the witness. `52596e38452269a18d0277887c2edeb190921aae` adds fixture-only native path overrides for Check Interpreter and the census (`tests/Antiphon.E2E/Fixtures/AntiphonAppFixture.cs:660`). The stored Review checkpoint reported 2/2 for `AntiphonAppFixtureHostPathTests` (`docs/investigations/2026-11-09-why-missed-landing-split-budget.md:35`). This was a Linux fixture path leak in the opposite direction.

### Configuration and consumers on master

A JSON scan for string values beginning with a drive letter, colon and backslash found four keys in `server/appsettings.json`, one in `src/Antiphon.SessionRunner/appsettings.json`, and zero in `Antiphon.AppHost/appsettings.json`. The count describes checked-in drive-rooted defaults across those files.

| Key | Binding and use |
| --- | --- |
| `Git:WorktreeBasePath` | Windows default at `server/appsettings.json:17`. Startup checks the index-lock threshold and registers `GitInspectionSettingsValidator` at `server/Composition/AntiphonComposition.cs:88`. That validator checks numeric inspection limits (`server/Application/Settings/GitInspectionSettingsValidator.cs:7`, last changed by `a4207bf702eca3c911c43f4f056e490db484f6ea`). The worktree manager calls `WorktreeRoots.Resolve` (`server/Infrastructure/Git/WorktreeManager.cs:717`), which checks for blank input, resolves the path and can create the directory (`server/Infrastructure/Git/WorktreeRoots.cs:9`). |
| `ZombieCensus:SessionLogPath` | Windows default at `server/appsettings.json:229` and documented backslash form at `server/Application/Settings/ZombieCensusSettings.cs:29`. The startup validator is registered at `server/Composition/AntiphonComposition.cs:242`. It rejects an empty log path and enabled census off Windows (`server/Application/Settings/ZombieCensusSettingsValidator.cs:53`, last changed by `65b4aa4b6760718832d6e9f7afb7eeead669c4f4`). The census uses the path to locate manifests and ANSI logs (`server/Infrastructure/Agents/ZombieCensusService.cs:156` and `:196`). |
| `Delegation:CheckInterpreterWorkingDirectory` and `Delegation:DiagnoseWorkingDirectory` | Windows defaults at `server/appsettings.json:378`. The typed and configuration-shape validators are registered at `server/Application/Settings/DelegationSettingsRegistration.cs:14`. The typed validator omits both fields and the shape validator covers slot settings (`DelegationSettingsRegistration.cs:31`). The provisioners trim a supplied path (`server/Application/Services/CheckInterpreterProvisioner.cs:82` and `server/Application/Services/DiagnoseProvisioner.cs:80`). The common provisioner creates that directory (`server/Application/Services/StandingSpecialistProvisioner.cs:194`). |
| `SessionRunner:SessionLogPath` | Windows default at `src/Antiphon.SessionRunner/appsettings.json:3`. The runner binds the section at `src/Antiphon.SessionRunner/Program.cs:61` and resolves its runtime before the adoption sweep at `:228`. It uses the path to create and write session logs (`src/Antiphon.SessionRunner/SessionRunnerRuntime.RunnerSession.cs:488`). The launcher supplies a forward-slash override on native Windows (`scripts/lib/Antiphon.Nightly/WindowsPhoneHome.cs:144` and `:168`, `c983e5269f0e1d8e62947dfb2532debef8183d28`). `Env_table_matches_the_start_command` asserts that spelling (`tests/Antiphon.Tests/Scripts/C1744G3PhoneHomeSupervisionTests.cs:77` and `:88`). |

The deployed Linux configuration supplies POSIX paths for all five keys (`docker-compose.server2-server.yml:88`, `:90`, `:97`, `:98` and `:161`). Windows phone-home workspace and repository paths also have an explicit forward-slash convention on the wire (`docs/docker-stack.md:2357`). The slash rules in `server/Application/Settings/WorktreeCleanupSettingsValidator.cs:24` are for worktree-relative exclusion globs.

### Read-only probe transcript

PowerShell loaded existing DLLs and used Microsoft configuration binding with synthetic in-memory values. A PE CodeView GUID and stamp check matched the portable PDBs to the DLLs. Every probed source document checksum matched the worktree file, and the worktree was clean at the pinned master SHA. Git's separate index-lock predicate was evaluated directly. The census used its explicit simulated-Windows validator overload. The Windows launcher helper only generated environment strings in memory.

```text
source=server/Infrastructure/Git/WorktreeRoots.cs linked-pdb=True source-matches=True
source=server/Application/Settings/GitSettings.cs linked-pdb=True source-matches=True
source=server/Application/Settings/GitInspectionSettingsValidator.cs linked-pdb=True source-matches=True
source=server/Application/Settings/ZombieCensusSettings.cs linked-pdb=True source-matches=True
source=server/Application/Settings/ZombieCensusSettingsValidator.cs linked-pdb=True source-matches=True
source=server/Application/Settings/DelegationSettings.cs linked-pdb=True source-matches=True
source=server/Application/Settings/DelegationSettingsRegistration.cs linked-pdb=True source-matches=True
source=scripts/lib/Antiphon.Nightly/WindowsPhoneHome.cs linked-pdb=True source-matches=True
git input=C:/Antiphon/worktrees bound=C:/Antiphon/worktrees inspection=True inline-index-lock=True
git input=C:\Antiphon\worktrees bound=C:\Antiphon\worktrees inspection=True inline-index-lock=True
git input=/work/worktrees bound=/work/worktrees inspection=True inline-index-lock=True
census input=C:/logs/antiphon/session-runner enabled=True simulated-windows=True
census input=C:\logs\antiphon\session-runner enabled=True simulated-windows=True
delegation check=C:/logs/antiphon/specialist diagnose=C:/logs/antiphon/specialist typed=True
delegation check=C:\logs\antiphon\specialist diagnose=C:\logs\antiphon\specialist typed=True
delegation check=/work/specialists/probe diagnose=/work/specialists/probe typed=True
worktree relative input=card-probe-relative creation-base=/opt/powershell cleanup-base=/work/worktrees/ws-03-d5 same-root=False
SessionRunner__SessionLogPath=C:/Antiphon/runner/state/session-runner
SessionRunner__PtyHostDir=C:/Antiphon/runner/state/pty-hosts
```

## Structural defect

- Relative `Git:WorktreeBasePath` resolves from `AppContext.BaseDirectory` during creation and from the process working directory in card cleanup, retirement and legacy release when those bases differ. The probe compared the two expressions without creating a directory. `server/Infrastructure/Git/WorktreeRoots.cs:14`, `server/Application/Services/CardWorktreeCleanupExecutor.cs:331`, `server/Application/Services/TaskWorktreeRetirementService.cs:952`, `server/Application/Services/DesktopLegacyReleasePolicyService.cs:837`.

## Remaining uncertainties

- The probe confirms validation acceptance. A native Windows host boot and downstream failure with a slash-form value remain unverified. The original warning names neither an exact failing consumer nor a retained Windows incident transcript.
- The live desktop's effective overrides and the contract boundary for the runner's generated local paths remain unverified. Expanding the rule to that runner could affect the supported Windows launcher. It also matters whether an absent Git key should be covered since the typed fallback is `/tmp/antiphon-worktrees` (`server/Application/Settings/GitSettings.cs:11`).
- No product build, test suite, or service launch was run. The first board read refreshed the CLI's ignored launcher cache.

## Not done, noted

- Estimated M for the cross-host card. The bounded server change would add key-specific separator checks to the existing Git, Delegation and ZombieCensus options validation, witnessed by a focused `WindowsPathSettingsValidationTests` class covering both Windows spellings and the Linux control. Runner scope depends on resolving the launcher contract above.
