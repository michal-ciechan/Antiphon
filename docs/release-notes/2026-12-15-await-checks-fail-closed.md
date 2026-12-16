# await-checks fails closed (CARD-2534)

Bot approval no longer passes `await-checks` on a result it could not read. A check read the code host refuses (403) or hides (404),
or, with `Review:Policy:RequiredChecks` unset, a required list it cannot read in full (branch protection 403, a protection 404 other
than GitHub's `Branch not protected` / `Required status checks not enabled`, or a ruleset 403) now keeps the wait pending with a
`CI unknown:` summary (AwaitingChecks, no approval) instead of approving. A `RequiredChecks` list that names only ignored checks
(Antiphon's own `antiphon/*` statuses, or names matching `IgnoreChecks`) counts as unset.

The `ChecksTimeoutMinutes` deadline is checked only when the wait is refreshed: a poll pass, a later check event, or a manual
`POST /api/review-polling/poll` (a push starts a new iteration instead). Poll passes run only with `Review:Polling:Enabled`, which is off by default, so on a webhook-only
install a `CI unknown` run has no automatic deadline: it stays in AwaitingChecks until an event or a manual poll finds it past the
deadline (then it goes to the owning team's approval gate) or the checks become readable. CARD-2535 tracks a deadline that does not
depend on polling.

Action for installs whose GitHub App lacks **Administration: read**: every PR parks at `CI unknown` until you grant that permission,
set `RequiredChecks` for the repo, or set `WaitForChecks: off` for a repo that deliberately has no CI.

See [required-checks.md](../features/012-review-engine/required-checks.md#an-unknown-result-never-approves-card-2534).
