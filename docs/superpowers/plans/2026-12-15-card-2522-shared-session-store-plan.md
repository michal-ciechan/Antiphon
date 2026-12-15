# CARD-2522: shared reviewer session without a writable session store

Card: CARD-2522 (GitHub #292). With `Review:Reviewers:Session=shared`, a reviewer whose Claude Code cannot write its session store
(read-only `HOME`, no `CLAUDE_CONFIG_DIR`) fails every `--resume` with `No conversation found with session ID`. Each follow-up group then
starts a new session, the next group tries to resume that one and fails the same way, and the chain still runs one group after another.

## Slices

- **S1 (red):** compiling scaffold (the new members exist, with no behaviour) and the CARD-2522 tests.
- **S2 (fix):**
  1. `Review:Reviewers:SessionConfigDirectory` (absolute path; validated). Empty: a shared-session `claude-code` call gets a private
     `CLAUDE_CONFIG_DIR` (`<work root>/claude-config`) only when the server sets none, `~/.claude` (else the home folder) is not writable
     and it holds no `.credentials.json` sign-in. Environment credentials are untouched; one-shot calls are untouched.
  2. `ClaudeCliProcess.SafeDiagnostic` maps `no conversation found` to the fixed public reason `CLI found no conversation to resume`
     (`ReviewReviewerSessions.NoConversationDiagnostic`); the session id stays redacted.
  3. Fan-out: a resume failing with that reason marks the group `session.storeUnusable: true` and runs it on its own (no session sent, as
     `per-group`). Every chained group of the run not yet started does the same at once, without waiting (also on later passes, read back
     from the stored outputs). The server logs one warning per run, and the fan-out records one run warning.
  4. `FanOutOutput.SessionResumed` / `SessionFallbacks` and the same two fields on each eval case score.
  Ask 4 of the card (a start-up warning) is not done: the private directory makes it unnecessary for the case the card describes.

## Verification

- **V-1:** a resume failure whose stderr is `No conversation found with session ID: <id>` gives a message containing the public reason
  and not the id.
- **V-2:** the config directory moves only for a non-writable default with no `CLAUDE_CONFIG_DIR` and no sign-in file. The setting always wins.
- **V-3:** start and resume calls carry the same `CLAUDE_CONFIG_DIR` (the setting), the directory exists, and a one-shot call carries none.
- **V-4:** with a three-group chain and every resume failing as above, there is exactly one resume attempt in the run. The failing group
  and the third group run with no session. The fan-out counts 0 resumed and 2 fallbacks, and there is one run warning.
- **R-1:** the existing C270 shared-session tests stay green (chain order, flags, follow-up prompt, own-share totals, end-to-end resume).

### Checkpoints

One isolated build and one exact filter per row. Neither class has `[Arguments]` methods. `ReviewReviewerSessionTests` and the partial
`ReviewEndToEndApiTests` are the only classes with those prefixes. CP-1 runs at the S1 commit and CP-2 at the S2 commit.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2522-red/` | s1-red | `/*/Antiphon.Tests.Review/(ReviewReviewerSessionTests*)\|(ReviewEndToEndApiTests*)/C2522_*` | V-1, V-2, V-3, V-4 | 4 executed, 4 failed (no public reason, no moved directory, no `CLAUDE_CONFIG_DIR`, the chain keeps resuming) | 4 | 15 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2522-green/` | s2-green | `/*/Antiphon.Tests.Review/(ReviewReviewerSessionTests*)\|(ReviewEndToEndApiTests*)/(C270_*)\|(C2522_*)` | V-1, V-2, V-3, V-4, R-1 | 10 executed, 0 failed or skipped | 10 | 15 |
