# CARD-0278 — Guard Codex tests with isolated CODEX_HOME

**Partly done.** At `origin/master` `ec0c75d92c6db9abbf191a5af177b6c199f94b2d`, the headed and stub-proxy paths traced here all explicitly set `CODEX_HOME`. The stub paths use temporary homes. The headed real-service paths share a persistent test home, and there is no common refusal before filesystem writes or launch when the resolved home is the desktop home. The remaining guard gap is confirmed from the master source. Next stage is Plan.

## Card and history

The Antiphon board card `003e897d-f68e-4fa5-9672-8f9c76fbbd90` is in Backlog. The stored description requires one fixture or launcher to create a temporary home for every headed and stub-proxy test and refuse the resolved desktop home before launch. It requires the stub to see a per-run nonce. CARD-0254 S4 specifies the same home requirements (`docs/superpowers/plans/2026-08-31-card-0254-agents-md-size-optimization-plan.md:249`, `552132be9cd795970fc6fc3527b974e7712fc334`).

| Revision | Stored row | Reason |
|---|---|---|
| 1, 2026-09-02 | `b965f57d-b3bc-46cb-abf3-3fafcdc8bef1` | CARD-0039 migrated the importance from legacy priority 0. |
| 2, 2026-11-26 | `01a2193f-d887-7055-8dfd-18a87bc63d10` | Additive label sweep. The saved description still specifies the temporary home, refusal and nonce. |

The card and both revision rows were read in full through the board-scoped `GET /api/cards/CARD-0278` and `GET /api/cards/CARD-0278/revisions`. Both returned HTTP 200. These are the reads behind `card get` and `card history` (`scripts/lib/Antiphon.Nightly/CardCli.cs:719`, `:1108`, `:1115`). This checkout lacked the cached CLI and .NET SDK, so the investigation used the HTTP reads directly.

## Master evidence

- CARD-0118 established ordinary home isolation in `1e1f89c4bd24fdd34a7be0a985ac0f5629d40705`, before CARD-0278 was filed. The headed gates require opt-in and a pre-seeded login under `%LOCALAPPDATA%\Antiphon\codex-test-home`. `HeadedCodexGate.RealServiceEnv` and `CxSession.HeadedEnv` supply that fixed path (`tests/Antiphon.Tests/Agents/HeadedCodexGate.cs:29`, `:48`, `:60`; `tests/Antiphon.Agents.Pty.Tests/CxSession.cs:28`, `:32`, `:88`). The source trace found seven headed PTY launch sites using `CxSession.HeadedEnv()` across `CodexCanaryTests`, `CodexComposerCanaryTests`, `CodexDoneDetectionCanaryTests`, `CodexMcpBootProbeTests` and `CodexOverlayCanaryTests` under `tests/Antiphon.Agents.Codex.Tests/`. The headed runner round trip supplies `HeadedCodexGate.RealServiceEnv()` at `tests/Antiphon.Tests/Agents/CodexAdapterIntegrationTests.cs:94`. The Codex test project links the `CxSession` source (`tests/Antiphon.Agents.Codex.Tests/Antiphon.Agents.Codex.Tests.csproj:49`, `c25e807be2282fed4ba3fea284932ac3c0cd6468`).
- Eleven real-CLI stub setup sites across five classes under `tests/Antiphon.Tests/Agents/` pass a temporary path to `RealCliStubEnv.ForCodex`: `CodexRealCliStubProxyCanaryTests.cs:53`, `:123`, `:187`, `:269`; `CodexHerdrRealCliStubProxyCanaryTests.cs:58`, `:221`; `CodexBootWedgeProbeTests.cs:62`, `:283`, `:504`; `CodexCommandLengthSessionTests.cs:123`; `CodexBootPointerCanaryTests.cs:62`. The direct exec launcher applies the overlay after copying the inherited environment (`RealCliStubProcess.cs:36`). The CARD-0167 agent-control canary also asserts the chosen home at the runner boundary before process creation (`CodexRealCliStubProxyCanaryTests.cs:282`, `:288`). The direct and agent-control canaries check the nonce on `POST /v1/responses` (`:71`, `:314`).
- The stub setup checks only for a nonblank home argument before calling `SeedCodexHome`. The seed makes the supplied directory and uses `File.WriteAllText` for `auth.json` and `config.toml`. `Path.GetFullPath` runs later when the overlay is built. A writable desktop home supplied here would have its files replaced with fixture content before Codex started. This is reconstructed from `src/Antiphon.FakeLlmApi/RealCliStubEnv.cs:82`, `:95`, `:103`, `:119`, `:124`, and `:154`. The auth write was introduced in `cec61de2b2bfc4dcbda643cbb3bc8269cabeacbf`; the config write followed in `13c1e9d4d8e60a4938c1f29fbafb001ef04afb3d`. Existing home tests check values returned by the helpers. There is no desktop-destination refusal witness in `tests/Antiphon.Tests/Agents/FakeLlmApiSelfTests.cs:193` or `:221`, or in `tests/Antiphon.Agents.Codex.Tests/CxSessionTestHomeTests.cs:10`.
- Stored launch evidence shows why the home matters. The CARD-0133 capture records the temporary-home CLI warning and a successful stub nonce, `/v1/models` and `UserPrompt` with the adjusted delivery gap (`docs/investigations/2026-08-30-card-0133-s0-harness-diagnosis.md:31`, `:45`). CARD-0660 records config and five SQLite stores created on first launch into an empty home before sign-in (`docs/investigations/2026-09-24-card-0660-codex-on-server2-runner.md:45`). `docs/agent-kinds.md:594` describes the default `~/.codex` rollout location and `:987` records the resulting Desktop thread-list contamination when a test inherits it.

## Other findings

- The opt-in offline `codex debug prompt-input` oracle is outside the card's headed/stub scope and starts with the inherited environment. Its actual writes on current Codex were unmeasured (`tests/Antiphon.Agents.Pty.Tests/OrchestratorWorkspaceLayoutCanaryTests.cs:104`, `:214`, `:238`, `:250`).
- Both interactive Herdr stub canaries classify a post-launch missing nonce as a skip, so a run can end without testing the stub route (`tests/Antiphon.Tests/Agents/CodexHerdrRealCliStubProxyCanaryTests.cs:151`, `:299`).

## Remaining uncertainty

The audit establishes the current call-site wiring and reachable overwrite by source inspection. It did not measure Windows path aliases or wrapper behavior, or observe current master writing to an operator home. No builds, test runs, Codex launches or desktop-home reads were performed.

## Not done, noted

M — A shared test-home guard before writes and launch spans `RealCliStubEnv`, `HeadedCodexGate` and `CxSession`; `FakeLlmApiSelfTests` is the direct witness for refusal before seeding, with `CxSessionTestHomeTests` covering headed isolation. Preserve operator-seeded login, temporary-home startup config and the stub nonce oracle.
