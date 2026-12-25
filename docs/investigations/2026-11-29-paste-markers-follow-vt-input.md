# Bracketed-paste markers follow the child's VT input mode, not the console host (2026-11-29)

## Question

On this machine (Windows 11 26H2, build 26300.10075), two contract tests fail:

- `PtyBracketedPasteContractTests.A_modern_conpty_delivers_the_markers_unchanged`
- `PtyBackendContractTests.The_production_write_path_delivers_the_markers_on_the_modern_backend`

In both, the body arrives whole but `ESC[200~`/`ESC[201~` do not. Does this mean real Claude
loses paste markers here, and so gets typed-input clipping back?

## Answer

No. The markers reach a child **if and only if the child has `ENABLE_VIRTUAL_TERMINAL_INPUT`
(0x0200) set on its console input**. That holds on every console host measured here, including
the inbox conhost. The tests fail because the `node.exe` on this machine's PATH (v24.0.2) predates
the Node change that turns VT input on in raw mode. Real Claude Code (2.1.332, Bun) does set VT
input, so it gets the markers through both backends.

## Measurements

The lab is a standalone C# pty host plus child. It loads any `conpty.dll` or the inbox
`CreatePseudoConsole`, answers DA1, writes `ESC[200~` + body + `ESC[201~` in one write, and
reports what the child read. It can also attach to a child's console and read its input mode.
It lived in the session scratchpad, so it was not committed.

### 1. Host × read API × VT input (300-byte body, child wrote `ESC[?2004h`)

| Host | ReadFile, VT on | ReadFile, VT off | ReadConsoleInputW, VT on | ReadConsoleInputW, VT off |
|---|---|---|---|---|
| inbox conhost 10.0.26100.10068 | markers | stripped | markers | stripped |
| shipped ConPTY 1.24.260710001 | markers | stripped | markers | stripped |
| Windows Terminal 1.25 OpenConsole (1.25.261109001) | markers | stripped | markers | stripped |

Newer NuGet packages (1.24.261001001, 1.25.261109001, 1.26.261109003-preview), swapped in with
`ANTIPHON_CONPTY_DIR`, fail the two tests in exactly the same way as the shipped package.

### 2. Real runtimes: the console mode they set, and what `stdin-probe.js` received

| Runtime | Input mode after `setRawMode(true)` | inbox | shipped modern |
|---|---|---|---|
| Node 24.0.2 (this machine's PATH) | `0x8`, no VT | stripped | stripped |
| Node 20.18.1, 22.12.0 | (old libuv, no VT) | stripped | stripped |
| Node 22.17.0 | `0x208`, VT | markers | markers |
| Node 24.22.3 | `0x208`, VT | markers | markers |
| Claude Code 2.1.332 (Bun), TUI at startup, no input sent | `0x208`, VT | — | — |
| This session's own Claude in Windows Terminal (live attach) | `0x208`, VT | — | — |

### 3. Clipping at the runtime layer (Node 24.22.3, one write)

Bodies of 1 400, 10 000, 43 200 and 100 000 bytes, typed or bracketed, through both hosts all
arrived complete (missing 0). Each was delivered as about 1 KB `data` events, 2 to 98 events, over
1 or 2 event-loop turns. With the markers present the TUI takes its paste path; typed-input
clipping happens in the TUI's own handling of bursts, not in the console.

## Why

- microsoft/terminal #18094 (by design): VT-encoded input, bracketed paste included, is given only
  to clients that asked for VT input. Writing `ESC[?2004h` is not enough. #15155 (2023) added
  bracketed paste to conhost under the same rule.
- libuv 1.51.0 added `UV_TTY_MODE_RAW_VT`. Node's `setRawMode(true)` uses it from **v24.2.0** and
  **v22.17.0** (nodejs/node#58358). Bun's `setRawMode` goes through the same libuv mode.
  - libuv silently retries without the VT flag if `SetConsoleMode` refuses it. A child that
    resets the console mode can also leave VT input off (libuv#5156, oven-sh/bun#31750).

## What this overturns

- **ADR 0002 and the CARD-0030 premise ("the inbox conhost strips the markers").** On this build
  the inbox conhost forwards them to a VT-input client, like OpenConsole does. The original
  measurement never recorded the child's console mode, and the inbox test is green here only
  because the node on PATH is too old.
- **`The_inbox_conhost_delivers_no_bracketed_paste_markers`** goes red on any machine whose node
  is 24.2+ or 22.17+. Its own doc calls that "a good failure": re-measure the inbox inline
  ceilings, which were sized for a TUI that never sees a paste.

## Not established

- Why the two modern-backend tests passed earlier with the same node 24.0.2, if they did. Nothing
  recorded the node version or the console mode at the time.
- Real Claude's mode was read at its startup screen, not at the moment of a delivered brief. A
  child process resetting the mode later would turn VT input off again (libuv#5156).

## Follow-ups (not done)

1. Make the node probe tests state their real precondition: require a node that sets VT input in
   raw mode, and skip with that reason otherwise. Or put node 24.2+ on PATH for the suite.
2. Restate the bracketed-paste contract tests as "markers iff client VT input, on both
   backends", and drop the inbox-strips assertion.
3. Re-measure the inbox inline brief ceiling on current Windows. Done 2026-11-30, see the two
   sections below.
4. Optionally, when PtyAgentRunner delivers a brief, check the child's input mode for 0x0200 and
   record it in the delivery log, so a TUI that lost VT input shows up as a fact rather than as
   clipping.

Follow-ups 1 and 2 landed in `9b9d99ed96`: marker tests refuse a node older than 24.2 / 22.17, and
the inbox-strips assertion skips on build 26300+, with a new test pinning that the markers arrive.

## Inbox ceiling re-measurement, transport half (2026-11-30)

`PtyBracketedPasteContractTests.Envelope_sized_pastes_arrive_whole_and_marked_on_current_windows`:
node 24.22.3 `stdin-probe.js` (raw mode, VT input on, `ESC[?2004h`), production write path
(`C1022InputMode.Encode`, one write, separate CR), Windows build 26300, conhost 10.0.26100.10068.

| Body bytes | Inbox conhost | Modern (shipped ConPTY 1.24) |
|---|---|---|
| 1 350 | whole, 50/50 lines, 200~/201~, 3 events | identical |
| 4 096 | whole, 151/151, marked, 5 events | identical |
| 16 384 | whole, 606/606, marked, 17 events | identical |
| 43 200 | whole, 1 600/1 600, marked, 43 events | identical |
| 86 400 | whole, 3 200/3 200, marked, 85 events | identical |

Every delivery arrived as 1 024-byte events over two event-loop turns on both backends. On this
build the two backends hand a VT-input TUI byte-for-byte the same paste.

**What was still open after this half** (closed by the next section). `BriefInlineMaxBytes` (900), `PtySingleChunkBytes` (1 024) and the inbox
reply ceiling were set from what real Claude's TUI kept, and the modern numbers (43 200 / 86 400)
from real Claude on the modern backend. Raising the inbox set to the modern one needs one run of
`PtyPasteMarkerExperiments.Real_claude_delivery_envelope` on this build: its
`production-inbox-control` row is the inbox delivery at 1 600 lines (43 200 bytes), and a clean
row there, ideally repeated at 3 200 lines, is the evidence a raise needs.
That is a live-Claude experiment, so it was not run here, and the inbox ceilings are unchanged. They
only apply where a Windows host falls back from the shipped pair, so the cost of leaving them is
that such a host spills briefs to a file instead of typing them.

## Inbox ceiling re-measurement, TUI half (2026-11-30)

`PtyPasteMarkerExperiments.Real_claude_inbox_envelope_on_current_windows` (explicit, headed): real
Claude Code 2.1.332 on Windows build 26300, driven through the production `PtyAgentRunner`, one
write per body, a fresh Claude process per trial, pasted into the composer and never submitted (no
model turns). The oracle is the composer's own line count.

| Case | Lines | Bytes | Kept | Verdict |
|---|---|---|---|---|
| modern control | 1 600 | 43 200 | 1 600 | WHOLE |
| inbox | 50 | 1 350 | 50 (2/2) | WHOLE |
| inbox | 600 | 16 200 | 600 (2/2) | WHOLE |
| inbox | 1 600 | 43 200 | 1 600 (2/2) | WHOLE |
| inbox | 3 200 | 86 400 | 3 200 (2/2) | WHOLE |

The inbox conhost on this build matches the modern envelope at every size. So `PtyDeliveryProfile`
now gives a local inbox backend on build 26300+ the modern numbers
(`DelegationSettings.InboxForwardingMarkersCeilings`: brief 43 200 B, reply 14 400 chars, single
write 86 400 B). It is still labelled `InboxConhost` and `IsPastePath` is true.

- The raise is corroborated like the modern one. The runner's capabilities gained
  `PtyForwardsPasteMarkers`, and a runner on the inbox conhost that does not report true (an
  older runner binary, or an older Windows build) keeps the conservative set.
- Unchanged: callers with no profile, phone-home runner-bound sessions (CARD-0490 keeps them on
  the inbox arm regardless of the reported backend), and builds below 26300.
- The trial now confirms Claude's "Allow external CLAUDE.md file imports?" prompt with the
  highlighted "No": the trial runs under the repo's `bin`, whose CLAUDE.md imports `AGENTS.md`.
