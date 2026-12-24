# Why missed: restart-apphost source-stamp contract pinned the removed dev-aspire spawn

rc qualification run 0c6601c5 (candidate rc-2026-12-23-66d8be764b17, pin `66d8be764b1712847543e94032723c8d3cf53ef2`), Impact group
104 on the Windows desktop: `SourceRevisionStampContractTests.Restart_apphost_refuses_an_unstamped_server` expected
`scripts/lib/Antiphon.Nightly/AppHostRestart.cs` to contain `var devArguments = new List<string> { "dev-aspire" };`. The test
reads source text, so the same failure reproduces on Linux.

## Introducing commit/card

introducing commit/card: fede09ae0386f59128f694b7382264a38c1641e3 (CARD-0427 S2). The relaunch became `schtasks /Run` of the
"Antiphon AppHost" logon task, so the restart is not killed with an agent session's Job. The task's action is autostart-apphost.
It runs dev-aspire, and dev-aspire still builds the AppHost with `-p:SourceRevisionId=<HEAD>`. That commit deleted the
`devArguments` line and `platform.StartCli`.

The protected behaviour still holds. Exit 5 still refuses a server whose `/api/version` does not name the intended SHA
(`AppHostRestartTests.A_different_loaded_sha_is_exit_5_...`). It also refuses an unstamped `"unknown"` version as `malformed`
(`AppHostCommonTests`). The source pin named the launch mechanism, not the refusal.

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- 1452516d (round 1) and 3c93bc81 (round 2), named in the plan's Checkpoints section; the final approving review id was not
  retrieved (the card API did not answer from server2). Every round ran the plan's closed checkpoint table:
  `/*/Antiphon.Tests.Scripts/(AppHostRestartTaskHandoffTests*)|(AppHostRestartTests*)|(AppHostCommonTests*)/*`,
  `/*/Antiphon.Tests.Scripts/(DeployLocalTests*)|(AppHostWorktreeGuardTests*)/*` and
  `/*/Antiphon.Tests.Invariants/DockerStackDocumentationTests/*`.

## Outside the selection

why the failing test was outside that selection (lane/category/path): Unit lane, Antiphon.Tests,
`tests/Antiphon.Tests/Infrastructure/SourceRevisionStampContractTests.cs`. The plan chose classes by name suffix around the
restart. It did not search the tests for the source path it edited. `tests/derived-impact-index.json` already mapped
`scripts/lib/Antiphon.Nightly/AppHostRestart.cs` to `LinuxServerRestartGateTests` and `SourceRevisionStampContractTests`. The
land-quicker scope (changed classes only) left the index's other classes to the rc.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`scripts/lib/Antiphon.Nightly/AppHostRestart.cs` -> `/*/Antiphon.Tests/Antiphon.Tests.Infrastructure/SourceRevisionStampContractTests/*`

## Exemption

none
