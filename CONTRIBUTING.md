# Contributing to Antiphon

This page explains the GitHub issue and pull request labels this repository uses, what each one
means, and which labels you set by hand versus which Antiphon sets for you.

The short version: **work is tracked on the Antiphon board as cards.** A GitHub issue that is linked
to a card is a mirror of that card. Its `status:*` and `priority:*` labels, and whether it is open or
closed, follow the card. To change them, move or edit the card, not the issue.

## Labels at a glance

| Label | Kind | Set by | Meaning |
|---|---|---|---|
| `bug` | Type | You | Something does not work as documented or intended. |
| `enhancement` | Type | You | A new feature or an improvement to an existing one. |
| `documentation` | Type | You | A change to docs only, or a docs gap. |
| `question` | Type | You | Needs more information before it can be worked. |
| `duplicate` | Resolution | You | Already covered by another issue or pull request. Link it. |
| `invalid` | Resolution | You | Not a real problem, or not actionable as written. |
| `wontfix` | Resolution | You | Understood, but we have decided not to do it. |
| `good first issue` | Triage | You | Small and self-contained; a reasonable place to start. |
| `help wanted` | Triage | You | Needs extra attention or an owner. |
| `status:backlog` | Status | Antiphon | The card is in **Backlog**: accepted, not started. |
| `status:in-progress` | Status | Antiphon | The card is **In Progress**: someone (or an agent) is working on it. |
| `status:review` | Status | Antiphon | The card is in **Review**: the change exists and is being checked. |
| `status:done` | Status | Antiphon | The card is **Done**. The issue is closed as completed. |
| `status:needs-decision` | Status | Antiphon | The card is in **Needs decision**: blocked on a question for the owner. |
| `status:canceled` | Status | Antiphon | The card is **Canceled**. The issue is closed as not planned. |
| `priority:low` / `priority:high` / `priority:critical` | Priority | Antiphon | The card's importance. Normal importance has no label. |
| `antiphon:skip` | Pull request | You | Antiphon's review engine does not review this pull request. |
| `antiphon:live-check` | Pull request | Tooling | Marks the scratch pull request used by the review engine's live GitHub check. |

## Status labels

Status labels are **owned by Antiphon**. The GitHub tracker sync derives exactly one `status:*`
label from the linked card's status (`TrackerSyncMarkers.StatusLabel`):

| Card status | Label | Issue state |
|---|---|---|
| Backlog | `status:backlog` | Open |
| InProgress | `status:in-progress` | Open |
| Review | `status:review` | Open |
| NeedsDecision | `status:needs-decision` | Open |
| Done | `status:done` | Closed, reason *completed* |
| Canceled | `status:canceled` | Closed, reason *not planned* |

How it behaves:

- **One status at a time.** On each sync Antiphon removes stale `status:*` labels and adds the
  current one. It uses GitHub's add and remove label calls, never a full replace, so other labels a
  person added are left alone.
- **Never backwards on its own.** The sync never moves an issue backwards in the order
  `status:backlog` -> `status:in-progress` -> `status:review` -> `status:done`. If you move an
  issue's label ahead of its card on GitHub (say to `status:review` while the card is still in
  Backlog), the sync leaves your label alone and logs it once. It only writes a label that is behind
  the issue's when the card itself moved (or was reopened) on the board since the last sync: that is
  a deliberate change and it wins. A label ahead of its card is not copied onto the card; move the
  card on the board to bring them back in step.
- **Otherwise Antiphon wins.** A card that is ahead of its issue, and the labels outside that order
  (`status:needs-decision`, `status:canceled`), are written from the card, and the next sync puts
  a hand edit of them back to match the card.
- **Closing and reopening.** When a card moves to Done or Canceled, or to any terminal column,
  Antiphon posts a closing comment and closes the issue. When a closed card is reopened on the board,
  Antiphon posts a comment and reopens the issue.
- **Not copied back.** `status:*` and `priority:*` labels are stripped when issue labels are imported
  onto a card, so a card never carries `status:done` as one of its own labels.

## Priority labels

`priority:*` labels are also managed. Antiphon writes them only for issues it created from a card
(export-origin), from the card's importance (`TrackerSyncMarkers.PriorityLabel`):

| Card importance | Label |
|---|---|
| Low | `priority:low` |
| Normal | none |
| High | `priority:high` |
| Critical | `priority:critical` |

For issues that started on GitHub and were imported, the card's priority is read from the issue's
labels instead. The import accepts `priority:<word>` or `priority/<word>` (`critical`, `high`,
`medium`, `low`), a number after either prefix, and `p1` to `p5`. A space after the colon is
allowed, which is why the older hand-made `priority: low` label is still read correctly. New labels
should use the no-space form, `priority:low`, which is what Antiphon writes.

## Type, resolution and triage labels

These are GitHub's default labels, set by people. Use one type label (`bug`, `enhancement`,
`documentation` or `question`) on every issue. Add a resolution label (`duplicate`, `invalid`,
`wontfix`) when closing an issue that will not be worked, with a comment saying why. Triage labels
(`good first issue`, `help wanted`) are optional. Antiphon carries these labels between issue and
card according to which side created the issue, and does not invent them.

## Pull request labels for the review engine

- **`antiphon:skip`**: Antiphon's review poller gives a pull request with this label no review run.
  It is the default value of `SkipLabels` for each polled repository (`ReviewPollingSettings`). Add
  it to pull requests you do not want reviewed automatically, such as release bumps or experiments.
- **`antiphon:live-check`**: the label the review engine's live GitHub check requires on its scratch
  pull request (`review-live-github --required-label`). Do not put it on ordinary pull requests. The
  scratch pull request carries `antiphon:skip` as well, so the poller ignores it.

## Hidden markers in issues and comments

Issues and comments that Antiphon writes end with invisible HTML comments, for example
`<!-- antiphon:card=... -->`, `<!-- antiphon:comment=... -->` and
`<!-- antiphon:system-comment=... -->`. The sync uses them to recognise the card an issue belongs to
and to tell its own comments apart from people's, so it never imports them back. Do not edit or
remove them.

## Where this is implemented

- Status and priority labels: `server/Application/Services/TrackerSyncMarkers.cs`,
  `TrackerBidirectionalSyncService.cs` and `TrackerCardStatePushService.cs`.
- Priority parsing on import: `server/Infrastructure/IssueTrackers/GitHubIssuesTracker.cs`.
- Card statuses: `server/Domain/Enums/CardStatus.cs`, and the board workflow in
  [docs/agent-card-lifecycle.md](docs/agent-card-lifecycle.md).
- Review engine labels: `server/Application/Settings/ReviewPollingSettings.cs` and
  [docs/features/012-review-engine/getting-started.md](docs/features/012-review-engine/getting-started.md).
