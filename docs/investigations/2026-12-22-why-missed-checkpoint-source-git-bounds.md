# Checkpoint source capture failed before the Linux child signalled readiness

## Introducing commit/card

`936a8d126bc68c272d675ca5612a54bfcdc47083` (2026-12-21) made `SourceSnapshot`
static, removed the instance `Capture` method and limited both source modes to
tracked files. The [operator decision](../agent-steering-log.md#2026-12-21---rc-checkpoints-warm-builds-tracked-files-only)
and commit identify no separate implementation card. The Linux witness belongs to CARD-1233.

## Approving reviews

The commit names no approving review. None of the 26 Review outcomes from the
previous cut through Linux run `20261222-051127-e873` identified this SHA or
change. The approving task, Full or Interim scope and executed selection remain unverified.

## Outside the selection

`CheckpointSourceGitBoundsTests.C1233_ToolSource` is a Linux-only Integration/Slow
case in `Antiphon.Tests.Checkpoints.Contracts`. Windows skips it. The change updated
the compiled callers, including `CheckpointSourceStateTests`. The constructor and
instance call inside generated PowerShell still compiled as string contents.
The fixture also counted an untracked file as dirty.

On Linux with PowerShell 7.5.4 the unchanged class passed once at `f7201d37f7ac`
and failed three times at `8c4df9bedbc4` and once at `520998188f51`. The child
reported a missing constructor at `capture.ps1` line 4 and closed stdout before
`C1233_READY`. A C# delegate now selects the internal `CaptureHead(string)`
overload at compile time. The child resolves that method in the same tool DLL.
A tracked edit alongside the untracked file keeps the expected dirty count at one.

The tracked reader also checks Git configuration and the system attributes path
outside the repository on first use. The old shim rejected `git var GIT_ATTR_SYSTEM`,
forcing a fallback to Git. The fixture now supplies those configuration probes
only on the cold capture. Both captures must agree, with no Git checkout reads
and no Git child at all on the warm capture.

## Cheapest pre-land check

`tools/Antiphon.Checkpoints/Evidence/SourceSnapshot.cs` -> `/*/*/CheckpointSourceGitBoundsTests/*`

Run this one class on Linux. The broader `checkpoint-linux-process-contracts`
entry in [impacted-classes.json](../../tests/impacted-classes.json) already covers this path.

## Exemption

None.
