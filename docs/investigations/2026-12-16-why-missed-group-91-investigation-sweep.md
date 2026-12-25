# Why group 91 missed the investigation sweep race

Windows rc run `691dca88` at `64dd138bc8ebd278a3a109c36a5e33d272416233`
recorded two investigation incidents for the same unclaimed session. The
single-session pass returned one. Its test ran from 09:53:40.4818412 to
09:53:42.5092370 UTC. The class's global sweep test ran from
09:53:40.4825054 to 09:53:43.3816169 UTC.

## Introducing commit/card

`ea665f3085ccc96715c4a97797677ee9afd02e7b` (CARD-0247 S3) gave every
cold session a recent dispatch. The global sweep could discover all of them
in the shared PostgreSQL database. Two independent sweeps can both read an
empty list of incident keys before either saves. Session-scoped assertions
then see both rows. The hosted supervisor awaits each pass in its timer loop.

## Approving reviews

The CARD-0247 Review stage query returned no rows, so no approving review
scope or filter could be verified. The introducing commit reports four of
four sweep tests passing.

## Outside the selection

The Integration class was covered at introduction. The missing check was
whether the global sweep could write to another test's session. A method
run alone has no competing writer. Even a class run can pass when the
global sweep reads after the direct pass commits. The regression check
puts a second cold session in the same test and verifies that the global
sweep ignores it. Only the positive case seeds a dispatch.

## Cheapest pre-land check

`**/OrchestratorInvestigationSweep*.cs` -> `/*/*/OrchestratorInvestigationSweepTests/*`

## Exemption

None.
