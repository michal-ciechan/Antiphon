# Untracked Codex patches from 2026-09-30

Two git diff files were left in the desktop checkout by tasks 6f30d2a2 and 08c8e223. They are stored here byte for byte. This note does not apply them.

CARD-0859 is Done: "Codex 0.158 desktop ready composer has no model row, startup parser times out Unknown." The file is 2026-09-30-card-0859-codex-startup.patch, dated 2026-09-30. It lets CodexStartupScreen treat a 0.158.0 footer ("GPT-5.6-Luna low" plus a path) as the model when no model: row was drawn, and it adds the footer-only ready fixture, the Windows sandbox fixture, and four readiness tests. The same diff also adds the phrase "Set up the Codex agent sandbox", which d07c7e070032ae0350c5ffbdcde44ab6bc62f97a attributes to CARD-0858. Two new-file headers name a temp directory on the a side; the b paths are the repository paths. That header is messy and not harmful. The card name still matches the startup change.

Master status: already applied. It shipped in d07c7e070032ae0350c5ffbdcde44ab6bc62f97a on 2026-10-01. Post-land review a5c4d4a7 was clean. Against origin/master b6b5fa925ef0530f19c9acda07f329fb8cd71f1c, git apply --check fails and git apply --check --reverse fails. The added logic, both fixtures, and the four tests are present. Reverse fails because e75d5460d4c44c71f086ec96e24c1346f64ff9a3 widened TryReadFooterOnlyModel from private to internal, and CodexStartupReadinessTests.cs now lives in tests/Antiphon.Agents.Codex.Tests/.

SHA-256: 248d70d1053dd9534dfbf886d064b11f7c23d76557635dc2fa38c127531e2a9b

CARD-0860 is Done: "Codex desktop newline-joined prompt leaves transcript unbound." The file is 2026-09-30-card-0860-codex-c4.patch, dated 2026-09-30. It points SessionInputLog.MatchesRecordedInput at PromptSubmissionMatch.IsConfirmedBy, adds the newline-joined tailer test, and logs "codex-startup ready" at Information. The card describes that log hunk, so the codex-c4 name is not a mismatch.

Master status: superseded. The same d07c7e070032ae0350c5ffbdcde44ab6bc62f97a landed this behavior. Against origin/master b6b5fa925ef0530f19c9acda07f329fb8cd71f1c both apply checks fail: src/Antiphon.SessionRunner/SessionInputLog.cs, tests/Antiphon.SessionRunner.Tests/CodexTranscriptTailerTests.cs, and server/Infrastructure/Agents/SessionRunner/RunnerCodexAdapter.cs are gone. MatchesRecordedInput now lives in src/Antiphon.SessionRunner.Abstractions/SessionInputLog.cs and calls IsConfirmedByNormalized, introduced by a410629e01af353b338bb1d88af06558f1b3057f. The tailer test is in tests/Antiphon.Agents.Codex.Tests/CodexTranscriptTailerTests.cs. The Information log is in src/Antiphon.Server.Codex/RunnerCodexAdapter.cs.

SHA-256: de49c49d6551868a4ec8e3bd5f0e439de38a5c5c0c64321e4f7cf6376c2d1855
