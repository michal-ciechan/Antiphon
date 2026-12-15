# CARD-2437 — Can Antiphon run Codex Astra 6.3 now?

**Production cannot dispatch `gpt-6.3-astra` today.** Both active runners have Codex 0.170.0. The serving Antiphon build predates the explicit alias. Master already has the alias, the 0.177.3 minimum, an image pinned to 0.177.4 and a working Linux boot-pointer reader. Account entitlement remains unverified. Qualifying and activating that existing support is the next step.

Observed 2026-12-15 UTC in task `4db3d599-6a92-4696-be94-a92cad581ac6`, at source `7ff7733643bd1c2aef2a60baede0e1f1dd7bff60`. Its task row has `cardId=null`. The matching Antiphon board card is CARD-2437, ID `5fd3ab2d-0875-4937-80a3-61c6192823e2`.

## Installed and published versions

| Source | Observation | What was executed |
|---|---|---|
| Standing server2, uid 1654 | `codex-cli 0.170.0` | Direct `codex --version`. `PhoneHome__RunnerId=server2`. The runner catalogue independently recorded 0.170.0 at 00:24:45Z, fresh. |
| Desktop, Windows | `0.170.0` at 00:25:35Z, fresh | `GET /api/session-runners` returned the desktop runner's own default-launcher probe. The runner executes `--version` and parses stdout. The earlier desktop shell also printed `codex-cli 0.170.0` and `npm ls -g` reported `@openai/codex@0.170.0` (stored task `86731533`, Dec 13). |
| server2-temp | Last reported 0.170.0 at 09:06:17Z on Dec 13 | Same GET, `codexCliVersionStale=true`, draining, acceptingNewWork=false. Its present binary needs a fresh smoke. |
| npm stable | `0.177.4` | `npm view @openai/codex version` returned `0.177.4`. |

Both fresh observations carried the `stderr_output` advisory. The probe uses a completed stdout banner for the version and permits that advisory. See `src/Antiphon.SessionRunner.Codex/CodexCliVersionProbe.cs:251`, `:320` and `docs/ops-http.md:83`.

## Exact model probes

On server2, `codex debug models --bundled` exited 0 with 14 models. As a control, the list contained one `gpt-6.2-astra` row. Each requested ID received one invocation of the following command from an empty working directory with a separate, fresh unsigned home and only PATH and temporary home settings supplied alongside NO_COLOR.

```sh
codex --no-daemon exec --ignore-user-config --ephemeral --skip-git-repo-check \
  --sandbox read-only --model "$id" --json 'reply OK'
```

| Exact ID | Installed 0.170.0 bundled rows | Published 0.177.4 catalogue rows | Installed CLI, exit and service result |
|---|---:|---:|---|
| `gpt-6.3-astra` | 0 | 1 | 1, HTTP 401 Unauthorized, missing authentication |
| `gpt-6.3-sol` | 0 | 0 | 1, HTTP 401 Unauthorized, missing authentication |
| `gpt-6.3` | 0 | 0 | 1, HTTP 401 Unauthorized, missing authentication |

The installed CLI parsed each model argument and attempted a Responses request. All three attempts stopped at authentication, before a model-specific service verdict. The CLI-upgrade skill requires a signed-in throwaway profile for that verdict and excludes the shared runner sign-in (`.claude/skills/antiphon-cli-upgrade/SKILL.md:32`). No such profile was supplied. The 401s establish neither account eligibility nor a model-specific rejection.

The 0.177.4 column counts exact `.models[].slug` matches in the tagged 15-row vendor catalogue. The Dec 13 investigation verified the linux-x64 tarballs against npm integrity and measured 0.177.1 without Astra and 0.177.3 with it (`docs/investigations/2026-12-13-card-2437-astra-6-3-cli.md:9`). OpenAI specifies 0.177.1+ for ChatGPT sign-in. Antiphon enforces 0.177.3, the first stable binary verified to bundle the slug. Only Astra qualifies among these three IDs. [Tagged catalogue](https://github.com/openai/codex/blob/rust-v0.177.4/codex-rs/models-manager/models.json), [0.177.3 release](https://github.com/openai/codex/releases/tag/rust-v0.177.3), [OpenAI account and CLI requirements](https://help.openai.com/en/articles/20001354-choosing-a-model-in-chatgpt).

## Why a production dispatch misses it

1. **Explicit selection.** `GET /api/version` returned `57d4ec4a22e205cd55f473aca6344f14b47f40f3`. `GET /api/model-availability` listed four Codex aliases (`gpt-6-astra`, `gpt-6.2-sol`, `gpt-5.6-luna`, `gpt-6.2-astra`). Its sole hold was ClaudeCode/fable. At that exact serving SHA, `server/Application/Core/ModelAlias.cs:35` enumerates those four Codex entries and `server/Application/Services/AgentTaskService.cs:5301` checks the normalized alias against the list. An explicit 6.3 task would return 422 `model_alias_unknown`. This is reconstructed from the live rows and their source. No task was created to elicit a 422.
2. **CLI eligibility after activation.** `git merge-base --is-ancestor ed84cef216 origin/master` exited 0. The same check against the serving SHA exited 1. The landed alias and its normalization are in `server/Application/Core/ModelAlias.cs:23`, `:48`, `:102`; the curated profile and hold form include it at `src/Antiphon.Server.Codex/CodexAgentKindIntegration.cs:124` and `client/src/features/orchestrator/ModelAvailabilityHoldForm.tsx:31`. The 0.177.4 pin is in `docker/session-runner-grok/Dockerfile:154`, its verifier at `docker/session-runner-grok/verify-codex-image.sh:11` and its contract at `tests/Antiphon.Tests/Infrastructure/CodexRunnerImageContractTests.cs:27`. On the new runner code, a fresh, matching 0.170.0 observation would refuse a cold 6.3 launch with 409 `codex_cli_model_unsupported` and name both versions. Unknown or stale observations skip this check. See `src/Antiphon.SessionRunner.Contracts/CodexCliVersion.cs:32` and `src/Antiphon.SessionRunner.Codex/CodexCliVersionProbe.cs:53`.
3. **Tier and matrix.** `src/Antiphon.Server.Codex/CodexModelLadder.cs:46` maps Frontier to 6.2 Astra on master. High/Medium resolve to 6.2 Sol and Low to 5.6 Luna. `server/Application/Services/ModelLevelAliases.cs:64` and `:76` delegate to the kind integration. Matrix entries store a kind and level, and `server/Application/Services/ComplexityChainService.cs:616` resolves the displayed alias. A change to the Frontier rung alone would affect explicit Frontier-level dispatches. It would reach zero of today's role cells.

`GET /api/complexity-chains` returned 45 rows. A separate `GET /api/complexity-chains?role=<role>` for each of the 14 roles confirmed all 42 effective cells, with zero stage pins and zero withheld results. Each cell listed ClaudeCode first and Codex second. The three any-role defaults use High/High. The recorded any-role reason reads “Operator 2026-12-14: Claude first then Codex for everything”.

| Roles | Hard, Medium and Easy each select | Effective cells |
|---|---|---:|
| Investigate, Plan, TestDesign, Code, Review, Debug, Coverage, Merge, Custom | Opus then Codex High / 6.2 Sol | 27 |
| Docs, Commit, Test | Sonnet then Codex Medium / 6.2 Sol | 9 |
| Mutation, Deploy | Haiku then Codex Low / 5.6 Luna | 6 |

**Scope of a later Frontier promotion.** The owners of the server rung and client fallback display are `CodexModelLadder.cs:46` and `client/src/features/delegations/taskVisuals.ts:39`. The published tier descriptions are `docs/agent-kinds.md:219` and `docs/orchestration-loop.md:1401`. Tests that assert current Frontier behavior include `CodexGpt63AstraTests.cs:46`, `CodexGpt62LadderTests.cs:37`, `CodexDelegateDispatchTests.cs:92`, `CodexCliObservationTests.cs:59`, `ComplexityChainRoleTests.cs:63` and `client/src/features/delegations/taskVisuals.test.ts:112`. For the full inventory, run `rg -n 'gpt-6\.2-astra|Gpt62Astra' src server client tests --glob '!derived-impact-index.json'`. It also finds effective routing, pool, availability, display and role-policy tests, plus historical fixtures and explicit 6.2 alias/floor tests with independent expectations.

The same search found no 6.2-specific pricing or token-limit entry required for dispatch. Review cost accounting looks up configured per-model or wildcard prices (`server/Application/Settings/ReviewProviderPriceSettings.cs:7`, `server/Application/Review/ReviewModelPricing.cs:39`). Context ceilings have a generic fallback (`server/Application/Settings/ContextWindowSettings.cs:11`). The 6.3 catalogue lists 272,000 context tokens and the existing 6.2 Astra row has the same size. Release qualification does not require a new rate or ceiling for admission.

## CLI behavior and remaining evidence

The measured 0.177.4 TUI introduced full-width rules above and below the composer. The original real-CLI boot test waited 60 seconds in `Unknown`. After the reader change, session `17372e0f-df68-4531-bd5e-0d7cfe0b851f` reached Ready in 1,891 ms. The queue typed the pointer, recognized full consumption and sent Enter. The canary requires the exact transcript `UserPrompt` and a loopback Responses request containing the pointer and requested model. This supports the existing rollout/transcript reader and wire format for this case. The catalogue supports Antiphon's explicit Frontier `xhigh` reasoning value. The measured change was in readiness and composer detection. See `tests/Antiphon.Agents.Pty.Tests/Fixtures/CodexStartup/v0177-provenance.md:21` and `:40`, `tests/Antiphon.Tests/Agents/CodexBootPointerCanaryTests.cs:151`, `src/Antiphon.Agents.Pty/CodexStartupReadiness.cs:303`, `src/Antiphon.Agents.Pty/CodexPointerComposerEvidence.cs:46`, `src/Antiphon.Server.Codex/CodexLaunchArgs.cs:59` and `docs/ai-agent-tui-configuration.md:24`.

Stored desktop Review `3900f187` validated run `20261213-101026-a954` at `4436127ac621943337bee8e66a1e0fc999baa086`. CP-6 (6.2 Sol) and CP-7 (6.3 Astra) each passed 1/1 on the Linux candidate. The full committed selection recorded 17 failures also reproduced at base. Its narrower run `20261213-105652-255b` passed 12/12 rows. The desktop Review validated those Linux receipts. The 11 real Windows Codex contract rows were still owed. No Windows candidate receipt or successful authenticated 6.3 host turn was identified in this investigation.

## Remaining work under the CLI-upgrade runbook

| Order | Owner and completion evidence |
|---|---|
| 1. Qualify 0.177.4 | The qualification delegate uses a scratch candidate and designated signed-in throwaway profile. Verify service access with `gpt-6.3-astra`. Close the Windows evidence gap with the real `CodexContractTests` and `CodexComposerContractTests` rows, zero skips. Use the exact candidate and a build slot per `docs/cli-upgrade.md:178`. The alias/floor/image, 0.177 readiness and real boot-pointer filters are in `docs/superpowers/plans/2026-12-13-card-2437-astra-6-3-cli-checkpoints.md:99`. Reuse valid candidate evidence and bind outstanding checks to the release candidate. |
| 2. Roll both hosts | The release orchestrator verifies a qualified rc contains the existing CARD-2437 changes. Use the staged server2 procedure, resolving the temp runner's actual state at census. Deploy temp, smoke, drain old, redeploy old, smoke, drain and retire temp. Require `codex-cli 0.177.4` from each Linux launcher as uid 1654. Upgrade the desktop global package to exactly 0.177.4 in an idle Codex window and verify the runner-resolved `codex.cmd --version`. See `docs/cli-upgrade.md:194`, `:218` and `:276`. |
| 3. Activate and prove delivery | The release orchestrator activates the qualified rc on the serving host after both CLI smokes. Use the deployment's canonical restart path and verify the expected SHA via `GET /api/version` (`docs/cli-upgrade.md:296`, `docs/docker-stack.md:2361`). Check the explicit alias in live availability. On desktop and server2 run a ladder control and an explicit Astra canary, then a checkable real-work turn. Require requested alias, rollout model, transcript `UserPrompt` and correct reply. The runbook also specifies the unknown/wrong-kind 422 controls (`docs/cli-upgrade.md:310`). |
| 4. Route after both smokes | The operator decides whether to promote Frontier and which role/complexity cells should receive it, including candidate order. Explicit-only use needs zero cell edits. Automatic use needs the approved rung and at least one eligible cell selecting Codex/Frontier. Verify the new effective cells and a Frontier turn without a model override. See `docs/cli-upgrade.md:351`. |

Allow **roughly half an engineer-day of hands-on work** for qualification, rollout, canaries and a small approved routing change, assuming a ready rc, a working test sign-in and green outstanding checks. The existing manifest budgets 88 minutes for a full checkpoint pass (`docs/superpowers/plans/2026-12-13-card-2437-astra-6-3-cli-checkpoints.md:25`). Each of two serial drains allows up to 240 minutes (`docs/cli-upgrade.md:241`, `:247`). Review, release queues, image builds, account provisioning and failed gates can extend elapsed time. The standing orchestrator has delegated authority for routine restarts and rollout within the documented gates. The operator owns the routing decision (`docs/orchestration-loop.md:19`, `docs/cli-upgrade.md:42`).

## Not done, noted

Qualify and activate the existing explicit-model support before requesting an operator decision on the Frontier rung and selected cells.
