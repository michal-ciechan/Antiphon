# Grok 1.0.92 Windows dashboard (Debug task 816ef93f)

`windows-dashboard-120x30.txt` is the rendered 120x30 idle dashboard of
`grok 1.0.92 (b06756fd6256) [stable]` on the desktop (ConPTY), transcribed from the
startup capture of probe task `52535250`, session `e6d5ec12-8292-4d1c-bb5a-84ed52d6eb80`
(`grok-startup-20261209T120924468Z-e6d5ec12...-d3e257d6....txt`, desktop temp, not committed).
The screen was identical in both startup windows; `RunnerGrokAdapter` logged
`outcome=Deadline screenReason=Unknown positives=0` against it.

Differences from the captured 1.0.41 dashboards (`card0778`, `card1004`):

- The composer box uses square corners `┌ ┐ └ ┘` instead of rounded `╭ ╮ ╰ ╯`.
- The header carries the branch and worktree path and a lower-case token count `1.8k / 256k`.
- The report showed the footer hint directly under the box. The 1.0.41 spacing (one blank row
  between box and hint) is exercised by the test as a variant, since the capture file itself
  was not reachable from the Linux runner.

The text is LF-separated, one line per terminal row, as `TerminalScreen.GetScreenText()` returns it.
SHA-256 (LF): `3cfbbefada35a98d7d721f16556361a17e5ab64dbadbe7f0970b877b5a8b0ed2`.
