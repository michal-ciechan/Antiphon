# Why the review browser test missed compact avatars

## Introducing commit/card

GitHub #289 landed as `c7412c7d61ae3929354eb434267f96bfd49ea184` and superseded CARD-2517.
The run header and decided gate use the same compact avatar. It puts the full identity
in the profile link's accessible name. The browser test still searched the surrounding
text for the author and approver.

Windows Full run `691dca88` at `64dd138bc8ebd278a3a109c36a5e33d272416233` reported the
author failure in group 9. The same method on Linux at
`1d8198c002281531d069c0c84fe4405eef407cad` reached Awaiting fixes and failed at line 100.
The captured link already had `aria-label="Dana Author (@dana)"` and `href="/people/dana"`.
Round 1 waits for the test to reply and push a fix. Waiting longer cannot supply the name.

After the pin, CARD-2540 (`8f6ffa954c2051a3ae8b8d50a7d7226e6561ae9f`) renamed Refresh
to Sync. Both success messages confirm that Antiphon re-reads the change from the code host.

## Approving reviews

CARD-2517 records an operator landing of #289. Its competing branch was retired.
No approving Antiphon task, Full or Interim scope, or executed filter for that direct
landing is recorded in the card or commit. The commit describes client tests.

## Outside the selection

The browser scenario lives in the OptIn E2E lane at
`tests/Antiphon.E2E/ReviewEngineE2ETests.cs`. Running `scripts/antiphon impacted-classes`
with the PersonChip, UserAvatar and ReviewRunPage paths returned no class or filter.
A client test for compact avatars cannot catch a stale Playwright text assertion.

## Cheapest pre-land check

`client/src/features/review/components/PersonChip.tsx` -> `/*/*/ReviewEngineE2ETests/*`

## Exemption

None.
