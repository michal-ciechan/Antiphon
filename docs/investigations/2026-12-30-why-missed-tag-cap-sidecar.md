# Why the TRX tag-cap test depended on scheduling

The Linux search for release 30a hit a null timing sidecar after publishing
the unterminated tag refusal.

## Introducing commit/card

The in-process timing conversion in `ea3dd33fcf487317e2d029800fd3325f5ab890bc`
used a stopped stopwatch for publication and `ReadSidecar(path)` for verification.
The latter starts its own 200 ms stopwatch.

## Approving reviews

The conversion commit records the move from the PowerShell driver to
`QualificationTimingTests`. I could not identify an approving Review or
verify a Full or Interim selection for this conversion.

## Outside the selection

Even a passing run of this Unit method in
`tests/Antiphon.Tests.Release/Scripts/QualificationTimingTests.cs` depended on
the second read finishing within budget. Giving the reader an expired watch
reproduced the null dereference. Production accepts null. The terminal update
records a refused read and the report skips that row.

The test now shares its stopped clock for both operations and checks the
scanner reached 262144 bytes, advanced at most one more 8192-byte buffer,
refused the input and left metrics empty.

## Cheapest pre-land check

`scripts/lib/Antiphon.Nightly/QualificationTiming*.cs` → `/*/*/QualificationTimingTests/*`.

## Exemption

None.
