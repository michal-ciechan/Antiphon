# Why the Windows YAML fixture failure escaped pre-land testing

Windows qualification run `c9402bd1` at `1732062b9db6cf33b3421e1e7ea5115f6fb3d4b2`
failed both the `human` and `review` cases of the removed-value test in
`antiphon-ordinary-all-group-116`. The raw `Values` string inherits the source file's
line endings. On a CRLF checkout, the LF-terminated tag snippet never matches.
`ReplaceFirst` used the returned index of `-1` as a slice boundary, throwing before
either case reached its review assertions. The qualification pin and the Debug base
`cf4760e9556ba3a20c33bffc175214f196cbb758` contain the same fixture blob.

## Introducing commit/card

CARD-2214 (GitHub #99) added the LF-terminated search in
`d318108ae9f7f3b364abadbfa9ab77dffa968981`. Task `1eeb06fe` landed it in
`377ac5ba0eedce420e1e1bfd05250c9a50e7938c`.

## Approving reviews

The `1eeb06fe` task record has no linked typed Review evidence, so a Full or Interim
review scope and exact approval filter are unverified. Its server2 report says
`ReviewSimpleChangeTests` passed after the #99 fix and that it also ran the strict-repo
release-value E2E case. Git records the batch merge.

## Outside the selection

The Unit class `tests/Antiphon.Tests/Review/ReviewSimpleChangeTests.cs` was selected
on Linux. Its LF checkout made the raw fixture and the escaped LF literal agree.
That run did not exercise the CRLF input that exposed the bug on Windows.

## Cheapest pre-land check

`tests/Antiphon.Tests/Review/ReviewSimpleChangeTests.cs` -> `/*/*/ReviewSimpleChangeTests/*`

Keep the explicit CRLF fixture and LF search in that class so the usual Linux row
exercises the mismatch. The regression also confirms that replacement stops at the
first match and emits LF throughout.

## Exemption

None. The earlier [migration SQL newline failure](2026-11-09-why-missed-transcript-prompt-stamp-migration.md)
came from the runtime's `AppendLine`. This case comes from the checkout's source bytes.
