# await-checks fails closed (CARD-2534)

Bot approval waits at `await-checks` with a `CI unknown:` summary when the code host refuses (403) or hides (404) the check runs
or commit statuses. An incomplete required list also blocks approval unless `Review:Policy:RequiredChecks` declares at least
one awaited check. Antiphon's own `antiphon/*` statuses and names matching `IgnoreChecks` do not count.

**CARD-2557** lets a GitHub App without **Administration: read** recover required checks from the branch with **Contents: read**.
After a protection 403 or ambiguous 404, Antiphon combines the protected branch's `contexts` and `checks[].context` names with
ruleset requirements. A complete list lets green CI proceed without an override. GitHub's explicit 404 messages
`Branch not protected` and `Required status checks not enabled` still skip the fallback. **GitHub #306:** the branch also shows
that classic protection requires no check (`protected: false`, or required status checks with `enforcement_level: off` or lists
given empty), so an unprotected repo or a ruleset-only branch needs no `RequiredChecks` or `WaitForChecks: off` row.

The `ChecksTimeoutMinutes` deadline is checked only when the wait is refreshed: a poll pass, a later check event, or a manual
`POST /api/review-polling/poll` (a push starts a new iteration instead). Poll passes run only with `Review:Polling:Enabled`, which is off by default, so on a webhook-only
install a `CI unknown` run has no automatic deadline: it stays in AwaitingChecks until an event or a manual poll finds it past the
deadline (then it goes to the owning team's approval gate) or the checks become readable. CARD-2535 tracks a deadline that does not
depend on polling.

If the branch read fails, does not say (no `protected`, or a protected branch without `required_status_checks` lists) or is
malformed, or the rulesets return 403, the list stays incomplete.
Grant the missing read permission or set `RequiredChecks` for the repo. Use `WaitForChecks: off` only for a repo that deliberately has no CI.

See [required-checks.md](../features/012-review-engine/required-checks.md#an-unknown-result-never-approves-card-2534).
