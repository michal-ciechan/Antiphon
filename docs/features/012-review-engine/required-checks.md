# Waiting for required checks before bot approval (GitHub #282)

A clean review used to be approved while CI was still running, or had failed. Now the default workflow waits for the PR's required
status checks (builds, lint, deployment checks and so on) before the bot approves it:

```
route[clean] -> needs-human-approval[no] -> await-checks[checks-passed] -> bot-approve -> merge-gate
                                            await-checks[checks-timeout] -> human-approve
                                            await-checks[push] -> intake
```

## What the wait does

`await-checks` reads the check runs and commit statuses on the reviewed head, and the checks the base branch requires (its branch
protection and its rulesets):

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
also reads the checks of a run that is awaiting them: the fallback for a missed event, and how the timeout is applied.

## Policy

Each key is under `Review:Policy`, can be set per repo under `Repos:<repo>`, and in a policy layer (`waitForChecks`, ...). Unset keys
stay out of the policy tree, so no policy hash moves.

| Key | Default | Meaning |
| --- | --- | --- |
| `WaitForChecks` | `required` | `required`: the branch's required checks and `RequiredChecks`. `all`: every check reported on the head too. `off`: no wait. |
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

Reading branch protection needs the GitHub App's **Administration: read** permission; the rulesets need only **Metadata: read**.

### An unknown result never approves (CARD-2534)

The wait passes only on what it could read. It stays pending (AwaitingChecks, on the bot, no approval), with a node summary starting
`CI unknown:`, when:

- the check runs or the commit statuses cannot be read (a 403, or a 404 that hides a missing **Checks: read** or **Commit statuses:
  read**): `CI unknown: cannot read the checks (...)`;
- `RequiredChecks` names no awaited check (it is unset, or names only ignored checks: Antiphon's own `antiphon/*` statuses or names
  matching `IgnoreChecks`) and the required list is unknown: the branch protection answered 403 (no **Administration: read**), or a
  404 other than GitHub's `Branch not protected` or `Required status checks not enabled`, or the rulesets answered 403:
  `CI unknown: cannot read the required checks (the branch protection of main could not be read: HTTP 403); ...`. The rulesets that
  could be read are still awaited, and a failed awaited check still fails the wait;
- the code host reads no checks at all (a local repository) while `RequiredChecks` names some.

**The timeout is not a clock (CARD-2535).** `ChecksTimeoutMinutes` is checked only when the parked wait is refreshed: a poll pass, a
later completed check event (`check_run`, `check_suite`, or a `status` that is not pending), or a manual `POST /api/review-polling/poll`
(a push starts a new iteration instead). Poll passes run only
when `Review:Polling:Enabled` is on, and it is off by default. So with polling off (a webhook-only install) a `CI unknown` run has no
automatic deadline: it stays in AwaitingChecks, with no approval, until an event or a manual poll finds it past the deadline (then
`checks-timeout` takes it to the owning team's approval gate) or the read succeeds. CARD-2535 tracks a deadline that does not depend
on polling.

So an install whose GitHub App lacks **Administration: read** parks every PR at `CI unknown` (to a person only as above) until it grants
that permission, sets `RequiredChecks` (then that list is the required list, besides what the rulesets name), or sets
`WaitForChecks: off` for a repo that deliberately has no CI. `ci-green` leaves the approval's "not checked" list only when at least
one awaited check passed.

## On the runs list and the review queue (GitHub #283)

Each row carries a small health badge: `✅ clean` (no open finding above the bar and every required check passed on the head),
otherwise the open findings by severity (`❌ 1 blocker · 2 major`, `⚠️ 1 major · 3 minor`; below-bar and advice findings left out),
the checks' state (`⏳ CI running (2/4)`, `🔴 CI failed: build`) and `👤 needs approval` at a human gate. Hovering it lists the open
findings (linked to the run's findings tab), each awaited check with its state (linked to the code host) and the open gate's reasons.

The list API returns the same: `checks` (the last read on the current head; absent until the run reaches `await-checks` or a
person's gate, and after a push until it is read again) and `clean`. Filter with `checks:failed`, `checks:pending`, `clean:true` or
`blocker:>0` ([queue-filters.md](queue-filters.md)).

GitHub #300: a run that needs a person (`needs-human-approval[yes] -> human-approve`, a human-review or a merge gate) never passes
`await-checks`, so the gate reads the checks itself, without waiting on them: when it opens, on each check event and refresh, and on a
poll when none are kept for the head or the kept ones are still pending or failed and were read `Review:Polling:GateChecksRefreshMinutes`
(10) or more minutes ago. So its badge, `clean:` and the team chaser (chasers.md) see where CI stands, and the open gate's panel on the
run page lists the required checks for the approver. With `WaitForChecks: off` they read `off` and nothing is asked of the host.

A repo workflow that leaves `await-checks` out (an overlay that keeps the old `needs-human-approval[no] -> bot-approve` edge) approves
without waiting, as before.
