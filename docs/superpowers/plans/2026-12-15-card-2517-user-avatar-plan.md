# CARD-2517 (GitHub #289): one compact UserAvatar everywhere

Code-stage plan written by the Code task (aed1f7d7): the card reached Code with no Plan stage, so this file records the scope
taken, the decisions, and the closed checkpoint list the task ran. Card platform: Any.

## Scope taken

- **Server.** `Users.ShortAlias` (up to 3 letters or digits, upper-cased) and `Users.DisplayNameEdited` (additive migration
  `AddUserShortAlias`). `GET /api/people/{login}` (profile: name, alias, e-mail unless the placeholder, role, service flag,
  teams, first/last seen, `canEdit`). `PUT /api/people/{login}/profile` (display name and alias). `GET /api/people` adds
  `shortAlias` and `isService`. Rules live in `PersonProfiles`.
- **Client.** `shared/people/UserAvatar` (sizes sm/md/lg; alias on a colour; robot for service accounts; full name in
  `aria-label`; hover card with full details and quick links; click opens `/people/<login>`), `features/people/PersonPage`
  (profile and the alias/display-name editor). Used by `PersonChip` (queue and runs author/assignee, gate assignee and
  decided-by, finding authors, run header), gate passes, the run header's opened-by, the queue's opened-by, BYOA activity,
  the card owner badge (board card assignee), the change page owner, review cost runs, release change authors, and the
  header user menu (plus a "Your profile" item).

## Decisions

- D-1. The profile id in `/people/<id>` is the login: `Users.UserName` is the unique person key since GitHub #235.
- D-2. Who may edit: the person themselves; an operator (which includes the bootstrap admin) for a service account only.
  Service account = `name[bot]`, `svc-*`, a login containing `delegate`, or `release-train` (server `PersonProfiles` and client
  `isServiceLogin` agree).
- D-3. An edited display name sets `DisplayNameEdited`; sign-in then stops overwriting it. Clearing it hands it back to the
  code host.
- D-4. Colour: FNV-1a of the lower-cased login into 12 Mantine palette colours, filled with `autoContrast` for light and dark.
  Within the directory, people sharing an alias step to the next free colour in login order (acceptance: same initials never
  share a colour while colours remain).
- D-5. `GET /api/people` is fleet data; a repository-scoped viewer cannot read it, and avatars then fall back to initials and a
  hashed colour.

## Deferred (not in this task)

- Chosen/uploaded icon and the assigned default icon (the companion default-icons issue).
- Hover-card local time and live status ("reviewing 2", "3 PRs waiting"), per-code-host login list, chat and identity-provider
  links, profile review stats and the #276 cost totals on the profile page. The profile links to the person's PRs instead.
- Session and agent owners: no client surface renders one today.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2517-people/` | people-api | `/*/Antiphon.Tests.TeamHome/(PeopleProfileApiTests*)\|(PersonProfilesTests*)/*` | V-1–V-5 | 24 executed, 0 failed | 24 | 12 | true |
| CP-2 | S1 | `CP-1` | team-home-adjacent | `/*/Antiphon.Tests.TeamHome/TeamHomeApiTests/*` | R-1 | 5 executed, 0 failed | 5 | 6 | true |
| CP-3 | S2 | n/a | client-new | `scripts/antiphon test-client --lint-path client/src/shared/people/UserAvatar.tsx avatarIdentity.test UserAvatar.test PersonPage.test noRawLoginInTables.test` | V-6–V-9 | 4 files, 31 tests, 0 failed | n/a | 3 | true |
| CP-4 | S2 | n/a | client-adjacent | `scripts/antiphon test-client --lint-path client/src/shared/UserMenu.tsx` + the 24 existing test files that render a changed component | R-2 | 0 failed | n/a | 6 | true |
| CP-5 | S1 | migrations row of `tests/impacted-classes.json` | migrations | `scripts/antiphon impacted-classes --range <base>..HEAD` filters | R-3 | 0 failed | n/a | 20 | true |

- V-1 a person edits their own alias and display name; the list carries them; blank clears.
- V-2 an edited display name survives the next sign-in; a cleared one follows the code host again.
- V-3 an alias over 3 characters or with punctuation/space is refused (422 validation_failed, the field error names ShortAlias).
- V-4 only the person, or an operator for a service account, may edit (403 otherwise); `canEdit` agrees.
- V-5 an unknown person is 404.
- V-6 alias initials, service flag and colours (two people with the same initials and the same hashed colour get different
  colours).
- V-7 `UserAvatar`: alias, full-name `aria-label`, `/people/<login>` link, robot, hover details, `PersonChip` is the avatar.
- V-8 the profile page shows the person and saves the editor; field errors show; no editor for someone else; 404 message.
- V-9 no component that draws a table renders a raw login (with a positive control for the detector).
- R-1 the existing team-home people/operator routes are unchanged.
- R-2 existing client tests of the changed surfaces stay green.
- R-3 the migration lane's whole-history and model checks accept `AddUserShortAlias`.
