import { ago } from '../run/runStorySeed'
import type { RuleChange, RuleChangeDispute } from './ruleChange'

const dispute = (prNumber: number, findingKey: string, title: string, login: string, name: string, said: string, days: number,
  more: Partial<RuleChangeDispute> = {}): RuleChangeDispute => ({
  repo: 'lumen/payments-api', prNumber, findingKey, title, login, name, said, won: 'person',
  threadUrl: `https://github.com/lumen/payments-api/pull/${prNumber}#discussion_r${4_200_000 + prNumber}`, at: ago(days * 24 * 60), ...more,
})

const base: Omit<RuleChange, 'id' | 'summary' | 'why'> = {
  status: 'proposed', kind: 'do-not-flag', repo: 'lumen/payments-api', repos: ['lumen/payments-api'], layerKind: 'repo', checkId: null,
    pathGlob: null, filePath: null,
  patchText: null, pullRequestNumber: null, pullRequestUrl: null, layerRepo: 'lumen/payments-api', problem: null, createdAt: ago(300),
    replay: null,
}

/** Suggested changes in every state, for payments-api and its team. */
export const RULE_CHANGES: RuleChange[] = [
  {
    ...base, id: 'rc-1', checkId: 'CHK-0142', checkTitle: 'A lock must cover the save', raised: 14, dismissed: 9, createdAt: ago(95),
      pathGlob: 'src/Refunds/**',
    summary: 'Do not raise it when a row version already rejects the second save',
    why: 'Three times the author showed that the table has a row version, set for all entities in ConfigureConventions. The second save '
      + 'fails, so the race cannot happen. Antiphon only looked at the entity\'s own configuration.',
    filePath: '.antiphon/review/checks/CHK-0142.patch.md',
    patchText: ['@@ -18,2 +18,6 @@ # @reviewer: do-not-flag', ' - The lock is held by the caller.',
      '+- The entity has a concurrency token. Look in `ConfigureConventions` of the DbContext',
      '+  too, not only in the entity\'s own configuration. The second save then fails with',
        '+  a concurrency error, so no update is lost.', ' '].join('\n'),
    replay: { falseAlarmsGone: 8, falseAlarms: 9, realLost: 0, real: 5 },
    disputes: [
      dispute(612, 'F3', 'Over-refund race: the save runs after the payment lock is released', 'asmith', 'Alice Smith',
        'It is set by the ConfigureConventions override in PaymentsDbContext, not per entity.', 0.07),
      dispute(604, 'F6', 'Webhook state is saved outside the lock', 'lnovak', 'Lena Novak',
        'Row version again. The second writer gets a concurrency error and retries.', 6),
      dispute(588, 'F2', 'Two payouts can update one balance', 'ksato', 'Kenji Sato', 'Balance has a row version, see PaymentsDbContext.',
        19),
    ],
  },
  {
    ...base, id: 'rc-2', checkId: 'CHK-0219', checkTitle: 'Contract changes need a version', raised: 11, dismissed: 6,
      kind: 'context-note', status: 'gated', createdAt: ago(26 * 60), pathGlob: 'src/Api/Contracts/**',
    summary: 'Additive fields do not need an OpenAPI version bump in this repository',
    why: 'The team bumps the version once per release, not per field. Two partner SDKs pin the version, so somebody should agree that '
      + 'they may see a new field late.',
    filePath: '.antiphon/review/context/notes.md',
      problem: 'Needs a person: Antiphon was only 55% sure that this is a rule and not a one-off.',
    patchText: ['@@ -0,0 +4,3 @@ ## CHK-0219', '+Applies to src/Api/Contracts/** only.',
      '+An additive, optional field does not need an `info.version` bump: the version is', '+bumped once per release.'].join('\n'),
    disputes: [
      dispute(612, 'F5', 'New PartialAmount changes the public refund contract', 'asmith', 'Alice Smith', 'We bump once per release.',
        0.11, { won: 'antiphon' }),
      dispute(597, 'F1', 'New field `settledAt` without a version bump', 'hmartin', 'Hugo Martin',
        'We never bump the spec for additive fields in this repo. Please stop raising it here.', 11),
    ],
  },
  {
    ...base, id: 'rc-3', checkId: 'CHK-0510', checkTitle: 'Rounding and currency', raised: 7, dismissed: 2, kind: 'severity',
      createdAt: ago(3 * 24 * 60),
    summary: 'Make it minor in test helpers', why: 'Both dismissals were in test helpers, where a rounding cent does not matter.',
      pathGlob: 'tests/**',
    filePath: '.antiphon/review/checks.patch.yaml',
      patchText: ['@@ -6,2 +6,4 @@ checks:', '   CHK-0510:', '+    - paths: ["tests/**"]', '+      severity: minor', ' '].join('\n'),
    replay: { falseAlarmsGone: 2, falseAlarms: 2, realLost: 1, real: 5 },
    disputes: [dispute(601, 'F4', 'Rounds before summing', 'cwei', 'Chen Wei', 'It is a test helper.', 4),
      dispute(590, 'F3', 'Hard-coded 100', 'cwei', 'Chen Wei', 'Only used in tests.', 16)],
  },
  {
    ...base, id: 'rc-4', checkId: 'CHK-0033', checkTitle: 'Inject the clock', raised: 23, dismissed: 5, status: 'evaluating',
      layerKind: 'team', repos: ['lumen/payments-api', 'lumen/ledger'], createdAt: ago(9 * 60),
    summary: 'Do not raise it in one-off scripts',
      why: 'Scripts under tools/ run by hand and have no tests that fake the clock. Seen in two repositories, so it is suggested for '
        + 'the team.',
    filePath: 'teams/payments-core/checks/CHK-0033.patch.md', layerRepo: 'lumen/review-layers', pullRequestNumber: 47,
      pullRequestUrl: 'https://github.com/lumen/review-layers/pull/47',
    patchText: ['@@ -9,1 +9,2 @@ # @reviewer: do-not-flag', ' - Generated code.',
      '+- One-off scripts under `tools/`: they run by hand and no test fakes their clock.'].join('\n'),
    disputes: [dispute(577, 'F9', 'DateTime.UtcNow in the backfill script', 'lnovak', 'Lena Novak', 'It runs once.', 24)],
  },
  {
    ...base, id: 'rc-5', checkId: 'CHK-0402', checkTitle: 'Retry windows', raised: 6, dismissed: 1, status: 'merged',
      createdAt: ago(12 * 24 * 60),
    summary: 'Read the SDK retry window from RefundOptions', why: 'The window moved to configuration in 3.3.0.', pullRequestNumber: 595,
      pullRequestUrl: 'https://github.com/lumen/payments-api/pull/595',
    disputes: [dispute(571, 'F1', 'Key TTL is shorter than the retry window', 'asmith', 'Alice Smith', 'It is read from options now.', 26)],
  },
]
