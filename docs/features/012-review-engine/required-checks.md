# Waiting for required checks before bot approval (GitHub #282)

A clean review used to be approved while CI was still running, or had failed. Now the default workflow waits for the PR's required
status checks (builds, lint, deployment checks and so on) before the bot approves it:

```
route[clean] -> needs-human-approval[no] -> await-checks[checks-passed] -> bot-approve -> merge-gate
                                            await-checks[checks-timeout] -> human-approve
                                            await-checks[push] -> intake
```

## What the wait does

`await-checks` reads the check runs and commit statuses on the reviewed head, and the checks the base branch requires through branch
protection and rulesets. Check runs are read in pages of 100, up to 1,000 per head; a head with more reads as `CI unknown`
(CARD-2536). The following outcomes describe the default `required` policy.

- **All awaited checks passed, or none is awaited:** the walk goes on to `bot-approve` at once. The approval's node summary then reads
  `CI: 3/3 passed`, and `ci-green` leaves its "not checked" list.
- **Some are still running (or a required one has not reported yet):** the run parks with status **Awaiting checks**, waiting on the
  bot. The node summary says which: `Waiting on CI: build, lint`.
- **An awaited check failed:** no approval. The run stays at the wait, still **Awaiting checks** but waiting on the author, and the PR
  gets one comment naming each failed check with its link (`required check failed: lint`). A push reviews the new head; a re-run that
  passes moves the run on to approval.
- **Still pending after `ChecksTimeoutMinutes`** (120): the wait gives up with `checks-timeout`, and the owning team's approval gate
  opens instead, so the bot never approves on unknown CI.

Antiphon's own statuses (`antiphon/review`, `antiphon/approval`, any `antiphon/*`) are never awaited, even when the branch protection
lists them, so approval can never wait on itself.

## Waking up

A run waiting for checks moves on as soon as the checks finish: the code host's `check_run` (completed), `check_suite` (completed) and
`status` (not pending) webhooks reach it through the trigger receiver (the Kafka consumer or the webhook endpoint). A check run names its
PR; a status does not, so it wakes every tracked run at that head. Antiphon's own statuses and pending statuses wake nothing. Every poll
also reads the checks of a run that is awaiting them, and so does the checks refresh (CARD-2535): every
`Review:Polling:ChecksRefreshSeconds` (120 s, at least 30, 0 turns it off), whether or not polling is on, it reads up to 10 waiting runs
again, rotating through them. This is the fallback for a missed event, and how the timeout is applied.

## Policy

Each key is under `Review:Policy`, can be set per repo under `Repos:<repo>`, and in a policy layer (`waitForChecks`, ...). Unset keys
stay out of the policy tree, so no policy hash moves. GitHub #299: `waitForChecks`, `failedChecksBlock` and `ignoreChecks` are approval
gates, like the human-gate keys: a layer written without review policy administration, or a run's overrides, may wait for more checks
but may not turn the wait off (or from `all` to `required`), let a failed check stop blocking, or ignore more checks. A repo's own
`.antiphon/review/policy.yaml` is held back only by guards, as for every other gate.

| Key | Default | Meaning |
| --- | --- | --- |
| `WaitForChecks` | `required` | `required`: the branch's required checks and `RequiredChecks`. `all`: every check reported on the head too. `off`: no wait. `watch` (GitHub #337): the same checks as `required`, but the bot approves while they run and watches them afterwards (below). |
| `WatchOnFailure` | `comment` | GitHub #337, under `watch`: what a check that fails after the approval does. `comment`: one PR comment naming it. `status`: the comment, and `antiphon/approval` set to failure (back to success once every awaited check passed). `dismiss`: the comment, and the bot's approval dismissed. |
| `FailedChecksBlock` | `true` | `false`: a failed awaited check is named in the summary but does not stop the approval. |
| `ChecksTimeoutMinutes` | `120` | Minutes to wait for pending checks before a person approves instead (1 to 10080). |
| `RequiredChecks` | unset | Check names (`*` matches any run of characters) awaited besides the branch protection's: for repos without branch protection. A name nothing has reported yet is pending. |
| `IgnoreChecks` | unset | Check names (`*` globs) never awaited, for example a bot's own status or an optional coverage check. |

```yaml
Review:
  Policy:
    RequiredChecks: [build, "deploy/*"]
    IgnoreChecks: ["codecov/*"]
    Repos:
      acme/docs:
        WaitForChecks: off
```

### Approve, then watch (GitHub #337)

`WaitForChecks: watch` lets the bot approve a clean PR while checks are pending or unreadable. A blocking failure holds approval
until it clears. The same rule applies on refresh, so a successful build can unblock approval even when an approval-counting check
is still pending. The `checks-passed` event routes the run to bot approval. The wait keeps the actual CI result.

When the bot posts or reuses an approval, the run watches that head even if all checks passed on the first read. Check events and
refreshes pick up reruns. Timed polls read unsettled checks every `GateChecksRefreshMinutes`. The last line of the approval summary
follows the current checks, as do the badge, `clean:` and the digest.

With `FailedChecksBlock: false`, the approval summary records a waiver. CI still shows failed. The same failed checks on that head
do not immediately trigger `WatchOnFailure`. A new set of failures triggers the configured action and a PR comment with links.
Once all checks pass, a failed approval status returns to success and the same check failing again counts as a new failure.

The merge step reads CI again and requires every awaited check to pass, even with a waiver or the merge gate off. If it refuses,
the PR stays open for a person or the code host to merge. Recovery alone never retries the merge. Lowering `waitForChecks` to
`watch` in a layer is a gate change, like `off`.

### Checks that count approvals

A check whose state depends on approvals (an approval bot's status such as "Bot PR by renovate requires 2 approvals (1 so far)", or a
"requires N approvals" ruleset status) cannot pass before the bot approves, and under `required` or `all` the bot approves only after
the awaited checks pass: the wait ends only when people add every approval, or at the timeout. Put such a check in `IgnoreChecks` (the
other checks passing is then enough), or use `watch`. While the wait holds the approval, a waiting check whose description speaks of
approvals is named in the summary with its description, for example `Waiting on CI: approval-bot/bot-review; approval-bot/bot-review
waits for approvals ("Bot PR by renovate requires 2 approvals (1 so far)"): Antiphon approves only after the awaited checks pass, so
list it in IgnoreChecks, or use WaitForChecks: watch`.

Each check keeps the code host's description of it (a status's description, a check run's output title). The run page shows the
awaited checks with their descriptions while the run waits for them (and while a watched run's checks are unsettled), and the
queue's health card lists them the same way, marking a check that waits for approvals.

### Finding required checks with read-only access (CARD-2557, GitHub #306)

The branch protection endpoint needs **Administration: read**. If it returns a permission 403 or an ambiguous 404, Antiphon
tries `GET repos/{owner}/{repo}/branches/{branch}` with **Contents: read**. A 404 that says `Branch not protected` or
`Required status checks not enabled` already establishes that classic protection requires no checks, so it skips this extra read.

When the branch reports `protected: true`, Antiphon combines `protection.required_status_checks.contexts` and
`protection.required_status_checks.checks[].context`. Either list can supply the names, and every supplied list must be well
formed. GitHub #306: the branch also shows that classic protection requires no check: `protected: false`, or a protected branch
whose `required_status_checks` has `enforcement_level: off` or lists that are given and empty. The protection's list is then empty
and complete. Antiphon adds the ruleset checks (**Metadata: read**) and waits for each distinct name once. With both sources
resolved, a green build can proceed without a per-repo `RequiredChecks` setting, and an unprotected repo or a ruleset-only branch
needs no `RequiredChecks` or `WaitForChecks: off` row.

### An unknown result never approves (CARD-2534)

The following cases keep the wait pending on the bot with an `AwaitingChecks` status and a summary starting with `CI unknown:`.

- Antiphon cannot read the check runs or commit statuses. A 403 or 404 can indicate a missing **Checks: read** or
  **Commit statuses: read** permission. The summary says `CI unknown: cannot read the checks (...)`.
- `RequiredChecks` is unset or names only ignored checks (`antiphon/*` or matches for `IgnoreChecks`) and the required list is
  incomplete. A refused or ambiguous protection read stays unresolved if the branch read fails, cannot confirm protection,
  or returns missing or malformed check data (given and empty lists prove none, GitHub #306). A ruleset 403 also leaves the list incomplete, even after successful
  branch recovery. The summary identifies the unavailable source, for example
  `CI unknown: cannot read the required checks (the branch protection of main could not be read: HTTP 403)`.
  Antiphon still waits for known requirements, and a failed awaited check still fails the wait.
- The code host reads no checks at all (a local repository) while `RequiredChecks` names some.

**The timeout (CARD-2535).** `ChecksTimeoutMinutes` is checked when the parked wait is refreshed: the checks refresh, a poll pass, a
later completed check event (`check_run`, `check_suite`, or a `status` that is not pending), or a manual `POST /api/review-polling/poll`
(a push starts a new iteration instead). The checks refresh runs whether or not `Review:Polling:Enabled` is on, so a run past its
deadline moves to `checks-timeout` (the owning team's approval gate) within one `ChecksRefreshSeconds` while at most 10 runs are
waiting, and within `ceil(n/10)` cadences with more. With `ChecksRefreshSeconds: 0` and polling off, only an event or a manual poll
applies it.

If the required list stays unknown, grant the missing read permission or set `RequiredChecks` for the repo alongside any discovered
requirements. A repo that deliberately has no CI can set `WaitForChecks: off`. `ci-green` leaves the approval's "not checked" list
only when at least one awaited check passed and none failed; a `FailedChecksBlock: false` waiver keeps it listed (CARD-2536).

## On the runs list and the review queue (GitHub #283)

Each row carries a small health badge: `✅ clean` (no open finding above the bar and every required check passed on the head),
otherwise the open findings by severity (`❌ 1 blocker · 2 major`, `⚠️ 1 major · 3 minor`; below-bar and advice findings left out),
the checks' state (`⏳ CI running (2/4)`, `🔴 CI failed: build`) and `👤 needs approval` at a human gate. Hovering it lists the open
findings (linked to the run's findings tab), each awaited check with its state (linked to the code host) and the open gate's reasons.

On the runs table, board and sections, an undismissed approval on the newest open gate changes the pink gate label to
`👤 GitHub approval by @lee at abc1234 · gate open`. The SHA identifies the commit Lee approved, which may predate the reviewed
head. The label omits the SHA if GitHub supplied none. The gate still needs a decision. A missing or dismissed approval leaves
`👤 needs approval`. The review queue keeps that short label and shows the full note for the row's own gate, including any dismissal.

The list API returns the same: `checks` (the last read on the current head; absent until the run reaches `await-checks` or a
person's gate, and after a push until it is read again) and `clean`. Filter with `checks:failed`, `checks:pending`, `clean:true` or
`blocker:>0` ([queue-filters.md](queue-filters.md)).

GitHub #300: a run that needs a person (`needs-human-approval[yes] -> human-approve`, a human-review or a merge gate) never passes
`await-checks`, so the gate reads the checks itself, without waiting on them: when it opens, on each check event and refresh, and on a
poll when none are kept for the head or the kept ones are still pending or failed and were read `Review:Polling:GateChecksRefreshMinutes`
(10) or more minutes ago. So its badge, `clean:` and the team chaser (chasers.md) see where CI stands, and the open gate's panel on the
run page lists the required checks for the approver. With `WaitForChecks: off` they read `off` and nothing is asked of the host.

GitHub #333 treats a read error such as a 404 on branch protection as unsettled. The badge shows `❔ CI unknown`,
`checks:unknown` finds it and the list API marks the snapshot `unknown: true`.

When new commits start no round, the run falls **behind** the PR head. If the API supplies `checks.latest`, the hover card,
the Checks column on the Findings tab and the run header's CI checks list **Reviewed** then **Latest**, each with its own short SHA, summary
and check links. Both stay visible after a successful reread. The reviewed result still drives the compact badge, `clean:`,
`checks:` and the team digest. Only when that read is unknown do they use the latest result. The badge then shows both states,
for example `❔ reviewed head: CI unknown · latest head: ✅ CI 3/3 passed`.

For a behind run that tracks checks or waits at a gate, sync and polling evaluate each head separately. A new latest SHA
gets an immediate read. After a read error, syncing again within `Review:Polling:GateChecksRefreshMinutes` (default 10 minutes)
can still show the old error until the next due sync or poll. Periodic recovery requires polling to be enabled. A change on
GitHub just after a read can also leave that snapshot out of date until the next read.

A repo workflow that leaves `await-checks` out (an overlay that keeps the old `needs-human-approval[no] -> bot-approve` edge) approves
without waiting, as before.
