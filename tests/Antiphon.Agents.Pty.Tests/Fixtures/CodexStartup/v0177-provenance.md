# Codex 0.177.4 captured idle composer (CARD-2437)

Measured, not derived. Captured 2026-12-13T09:49:38Z on server2 (runner container, uid 1654)
by `CodexBootPointerCanaryTests.Real_Codex_consumes_and_submits_the_boot_pointer`
at test commit `48a8df0eb5ac5c6a63d58c1e577c054f648ce246`, session
`e468fde9-50f2-43ab-827a-ffa12269f3da`. Production pty-host lane (UnixPty), production
`TerminalScreen` at 120 columns by 30 rows, TERM=xterm-256color.

Executable: codex-cli 0.177.4 unpacked from the npm tarball
`codex-0.177.4-linux-x64.tgz` (SHA-512 `0d1bc20aa46de24ac3013cb17046151c79e20ac846912943380c995e9d003ded72f45dd91650e734a6529c656d41550f86347f879b7819e4fc8c2a7f9149df17`,
equal to npm `dist.integrity`) into a scratch prefix, passed as `ANTIPHON_CODEX_EXE`.
Binary `package/vendor/x86_64-unknown-linux-musl/bin/codex` SHA-256
`3a06dba71debee8e224a2456767df20081b94478eae5341af05a8ba5f132885f`.

Argv: `--no-alt-screen --dangerously-bypass-approvals-and-sandbox --model gpt-6.2-sol
-c model_reasoning_effort=high -c disable_paste_burst=true -c check_for_update_on_startup=false
-c chatgpt_base_url="<loopback stub>" -c analytics.enabled=false` plus the
`RealCliStubEnv.ForCodex` loopback-provider overlay. Fresh throwaway `CODEX_HOME` from that
overlay (never `/state/codex`); no auth file was read and no model turn was spent.

The canary's ready gate stayed `Unknown` for 60 s on this grid (the 0.177 composer is drawn
between two full-width `─` rules, so the row above the model footer is a rule, not the
composer). That is the defect this fixture pins.

The `⚠ 1 warning · f2 to view` chip on the shortcuts row is Codex 0.177's
"could not create PATH aliases" warning: the overlay's `CODEX_HOME` is under `/tmp`.
A production home (`/state/codex`) does not raise it, so tests also classify the same grid
with the chip removed and label that variant derived.

| Payload | Bytes | SHA-256 |
|---|---:|---|
| v0177-idle.txt | 1417 | b4a27e61674e68c1c2a57f2f0d441fda205f42334005b654a17485f5360292d2 |
| v0177-idle.ansi | 6542 | 205b69654b49954171e57cf17a5317df47ea68fc0880ae1d8abf60f6a26c5148 |

`v0177-idle.txt` is the snapshot's `RenderedScreen` as written by the canary (all 30 rows,
no trimming). `v0177-idle.ansi` is the same snapshot's `RawOutput` from the first byte of
the session, unedited, beginning with the PATH-alias warning Codex prints before the TUI.
No redaction, trimming or ANSI stripping occurred.
