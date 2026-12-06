# Native slash-command receipt attribution

An ordinary `type:user` prompt with a UUID can satisfy the current `/remote-control` tag matcher. The regression witness reaches `Clear` with precisely that envelope after a 4 MiB transcript page refusal. [ClaudeDialogInputGuardTests.cs:223](../../tests/Antiphon.SessionRunner.Tests/ClaudeDialogInputGuardTests.cs#L223)

The installed Claude Code 2.1.327 has a native `type:system`, `subtype:local_command` stdout record with `commandRun.command:"remote-control"` on some dialog completions. An empty immediate completion or a skipped management dialog can consume the command without producing that record. The historical 2.1.228 `/compact` capture instead uses linked user rows, with `isMeta:true` on a separate caveat. [Captured `/compact` rows](../../tests/Antiphon.Tests/Agents/Fixtures/compact-full-manual.jsonl#L8)

The CARD-2292 investigation records the evidence behind the provider branches, sanitized row shapes, what the stored transcripts establish, and the proposed operator decision for unproven consumption. [Full investigation](2026-12-06-card-2292-remote-control-arm-state-machine-and-stopped-session-policy-refresh.md)
