# await-checks fails closed (CARD-2534)

Bot approval no longer passes `await-checks` on a result it could not read. A check read the code host refuses (403) or hides (404),
or, with `Review:Policy:RequiredChecks` unset, a required list it cannot read in full (branch protection 403, a protection 404 other
than GitHub's `Branch not protected` / `Required status checks not enabled`, or a ruleset 403) now keeps the wait pending with a
`CI unknown:` summary, so it times out to the owning team's approval gate instead of approving.

Action for installs whose GitHub App lacks **Administration: read**: every PR goes to a person after `ChecksTimeoutMinutes` until you
grant that permission, set `RequiredChecks` for the repo, or set `WaitForChecks: off` for a repo that deliberately has no CI.

See [required-checks.md](../features/012-review-engine/required-checks.md#an-unknown-result-never-approves-card-2534).
