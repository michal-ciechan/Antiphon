# CARD-2557 required checks for non-admin GitHub tokens

Use the existing GitHub REST client and default wait evaluator. Recover classic requirements only from a protected
branch with a nonempty, well-formed list. Keep ruleset visibility independent. No policy or timeout changes.

- V-1 covers the 403 and ambiguous 404 branch GET, either or both name formats, overlap and the ruleset union.
- V-2 covers unavailable, malformed or insufficient branch evidence and visible uncertainty with readable rules.
- V-3 covers ruleset 403 after recovery and older GitHub Enterprise without rulesets.
- V-4 covers passing, failed, pending and unreported builds without a repository override.
- R-1 preserves successful direct reads, both explicit negative responses, authentication failures and unreadable head checks.
- R-2 covers the path matches for server layering, test lane categories and fixture cleanup.

### Checkpoints

S1 runs the two classes against the pre-fix client. The new discovery and wait assertions should fail.
S2 repeats those classes and checks only the additional matching path rules. Use one isolated build per project
and group, with fake HTTP and no live services. Estimates are provisional and include the build in the first row
for each project. Check TRX durations after both groups.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2557-red/` | host-red | `/*/Antiphon.Tests.Review/GitHubCodeHostTests/*` | V-1, V-2, V-3, R-1 | 24 failed | 55 | 10 | false |
| CP-2 | S1 | `tests/Antiphon.Server.Review.Tests -> bin-c2557-wait-red/` | wait-red | `/*/Antiphon.Tests.Review/ReviewChecksWaitTests/*` | V-4 | 4 failed | 12 | 5 | false |
| CP-3 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2557-green-rw-cp-3/` | host | `/*/Antiphon.Tests.Review/GitHubCodeHostTests/*` | V-1, V-2, V-3, R-1 | 0 failed | 55 | 10 | false |
| CP-4 | S2 | `tests/Antiphon.Server.Review.Tests -> bin-c2557-wait-green/` | wait | `/*/Antiphon.Tests.Review/ReviewChecksWaitTests/*` | V-4 | 0 failed | 12 | 5 | false |
| CP-5 | S2 | tests/Antiphon.Tests -> bin-c2557-green/ | layer-lane | `/*/Antiphon.Tests.Invariants/(C1729LayeringGuardTests*)|(TestLaneCategoryGuardTests*)/*` | R-2 | 0 failed | 14 | 2 | false |
| CP-6 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c2557-guard-green/` | cleanup | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-2 | 0 failed | 1 | 2 | false |
