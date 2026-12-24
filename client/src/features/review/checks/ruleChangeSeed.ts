import { ago } from '../run/runStorySeed'
import type { DismissedWeek, Outcome, RuleChange, RuleChangeDispute, RuleChangeReplay } from './ruleChange'

const dispute = (prNumber: number, findingKey: string, title: string, login: string, name: string, said: string, days: number,
  more: Partial<RuleChangeDispute> = {}): RuleChangeDispute => ({
  repo: 'lumen/payments-api', prNumber, findingKey, title, login, name, said, won: 'person',
  threadUrl: `https://github.com/lumen/payments-api/pull/${prNumber}#discussion_r${4_200_000 + prNumber}`, at: ago(days * 24 * 60), ...more,
})

/** A file that adds `text` to `place` of a check's prompt, with the header Antiphon writes. */
const adds = (target: string, place: string, text: string) =>
  `---\npatches: ${target}\nprovenance:\n  tool: review-learn\n---\n@append ${place}\n${text}\n`
const tried = (falseAlarmsGone: number, falseAlarms: number, realLost: number, real: number, cases = 0): RuleChangeReplay =>
  ({ falseAlarmsGone, falseAlarms, falseAlarmsNew: 0, realLost, real, cases, casesFixed: cases })
const NOTHING = { needsPerson: false, mayApprove: false, mayOpenPullRequest: false, mayEdit: false, mayDismiss: false }
const MOVING = { ...NOTHING, mayDismiss: true }
const WAITS = { ...MOVING, needsPerson: true, mayApprove: true }

const base: Omit<RuleChange, 'id' | 'summary' | 'why'> = {
  ...NOTHING, raised: 0, dismissed: 0, disputes: [], status: 'proposed', kind: 'do-not-flag', repo: 'lumen/payments-api', repos: ['lumen/payments-api'], layerKind: 'repo', checkId: null,
    pathGlob: null, filePath: null,
  patchText: null, pullRequestNumber: null, pullRequestUrl: null, layerRepo: 'lumen/payments-api', problem: null, createdAt: ago(300),
    replay: null,
}

const DAY = 24 * 60
const merged = (n: number, days: number, checkId: string, checkTitle: string, summary: string, why: string, mergedBy: string | null,
  before: Outcome, since: Outcome, more: Partial<RuleChange> = {}): RuleChange => ({
  ...base, id: `rc-m${n}`, status: 'merged', checkId, checkTitle, summary, why, mergedBy, before, since, mergedAt: ago(days * DAY),
  createdAt: ago((days + 3) * DAY), pullRequestNumber: 640 - days, pullRequestUrl: `https://github.com/lumen/payments-api/pull/${640 - days}`,
  filePath: `.antiphon/review/checks/${checkId}.patch.md`, patchText: adds(`check:${checkId}`, 'do-not-flag', `- ${summary}.`),
  replay: tried(before.dismissed, before.dismissed, 0, 4), ...more,
})
const of = (dismissed: number, raised: number): Outcome => ({ dismissed, raised })

/** Twelve weeks of findings over every check. */
export const DISMISSED_WEEKS: DismissedWeek[] = [[21, 58], [24, 63], [20, 55], [19, 60], [17, 57], [18, 66], [13, 52], [14, 61], [12, 59], [9, 54],
  [10, 62], [8, 51]].map(([dismissed, raised], i) => ({ start: ago((12 - i) * 7 * DAY), dismissed, raised }))

/** Suggested changes in every state, for payments-api and its team. */
export const RULE_CHANGES: RuleChange[] = [
  {
    ...base, ...WAITS, id: 'rc-1', status: 'gated', pullRequestNumber: 638, pullRequestUrl: 'https://github.com/lumen/payments-api/pull/638',
    checkId: 'CHK-0142', checkTitle: 'A lock must cover the save', raised: 14, dismissed: 9, createdAt: ago(95),
      pathGlob: 'src/Refunds/**',
    summary: 'Do not raise it when a row version already rejects the second save',
    why: 'Three times the author showed that the table has a row version, set for all entities in ConfigureConventions. The second save '
      + 'fails, so the race cannot happen. Antiphon only looked at the entity\'s own configuration.',
    filePath: '.antiphon/review/checks/CHK-0142.patch.md',
    patchText: adds('check:CHK-0142', 'do-not-flag', '- The entity has a concurrency token. Look in `ConfigureConventions` of the DbContext\n'
      + '  too, not only in the entity\'s own configuration. The second save then fails with\n  a concurrency error, so no update is lost.'),
    replay: tried(8, 9, 0, 5, 3),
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
    ...base, ...WAITS, mayOpenPullRequest: true, mayEdit: true, id: 'rc-2', checkId: 'CHK-0219', checkTitle: 'Contract changes need a version', raised: 11, dismissed: 6,
      kind: 'context-note', status: 'gated', createdAt: ago(26 * 60), pathGlob: 'src/Api/Contracts/**',
    summary: 'Additive fields do not need an OpenAPI version bump in this repository',
    why: 'The team bumps the version once per release, not per field. Two partner SDKs pin the version, so somebody should agree that '
      + 'they may see a new field late.',
    filePath: '.antiphon/review/context/notes.md',
      problem: 'Antiphon was only 55% sure that this is a rule and not a one-off, so it did not open a pull request.',
    patchText: adds('check:CHK-0219', 'context', 'Applies to src/Api/Contracts/** only.\n'
      + 'An additive, optional field does not need an `info.version` bump: the version is\nbumped once per release.'),
    disputes: [
      dispute(612, 'F5', 'New PartialAmount changes the public refund contract', 'asmith', 'Alice Smith', 'We bump once per release.',
        0.11, { won: 'antiphon' }),
      dispute(597, 'F1', 'New field `settledAt` without a version bump', 'hmartin', 'Hugo Martin',
        'We never bump the spec for additive fields in this repo. Please stop raising it here.', 11),
    ],
  },
  {
    ...base, ...MOVING, mayOpenPullRequest: true, mayEdit: true, id: 'rc-3', checkId: 'CHK-0510', checkTitle: 'Rounding and currency', raised: 7, dismissed: 2, kind: 'severity',
      createdAt: ago(3 * 24 * 60),
    summary: 'Make it minor in test helpers', why: 'Both dismissals were in test helpers, where a rounding cent does not matter.',
      pathGlob: 'tests/**',
    filePath: '.antiphon/review/checks.patch.yaml',
      patchText: 'checks:\n  CHK-0510:\n    severity: minor\n',
    replay: tried(2, 2, 1, 5),
    disputes: [dispute(601, 'F4', 'Rounds before summing', 'cwei', 'Chen Wei', 'It is a test helper.', 4),
      dispute(590, 'F3', 'Hard-coded 100', 'cwei', 'Chen Wei', 'Only used in tests.', 16)],
  },
  {
    ...base, ...MOVING, id: 'rc-4', checkId: 'CHK-0033', checkTitle: 'Inject the clock', raised: 23, dismissed: 5, status: 'evaluating',
      layerKind: 'team', repos: ['lumen/payments-api', 'lumen/ledger'], createdAt: ago(9 * 60),
    summary: 'Do not raise it in one-off scripts',
      why: 'Scripts under tools/ run by hand and have no tests that fake the clock. Seen in two repositories, so it is suggested for '
        + 'the team.',
    filePath: 'teams/payments-core/checks/CHK-0033.patch.md', layerRepo: 'lumen/review-layers', pullRequestNumber: 47,
      pullRequestUrl: 'https://github.com/lumen/review-layers/pull/47',
    patchText: adds('check:CHK-0033', 'do-not-flag', '- One-off scripts under `tools/`: they run by hand and no test fakes their clock.'),
    disputes: [dispute(577, 'F9', 'DateTime.UtcNow in the backfill script', 'lnovak', 'Lena Novak', 'It runs once.', 24)],
  },
  merged(1, 5, 'CHK-0402', 'Retry windows', 'Read the SDK retry window from RefundOptions', 'The window moved to configuration in 3.3.0.',
    'Alice Smith', of(3, 6), of(0, 2), { kind: 'context-note', disputes: [
      dispute(571, 'F1', 'Key TTL is shorter than the retry window', 'asmith', 'Alice Smith', 'It is read from options now.', 9)] }),
  merged(2, 16, 'CHK-0118', 'Log without personal data', 'Do not raise it for hashed customer ids', 'The hash cannot be turned back into a customer.',
    'Hugo Martin', of(7, 15), of(1, 9)),
  merged(3, 19, 'CHK-0077', 'Every endpoint checks a role', 'Health endpoints need no role', 'They return only up or down.', 'Lena Novak',
    of(5, 8), of(0, 6)),
  merged(4, 33, 'CHK-0305', 'Tests assert something', 'Count snapshot files as an assertion', 'The snapshot is compared by the test runner.',
    'Hugo Martin', of(6, 21), of(6, 23), { kind: 'example' }),
  merged(5, 41, 'CHK-0251', 'No blocking calls', 'Do not raise it in Program.cs', 'Start-up code runs once, before any request.', 'Alice Smith',
    of(8, 14), of(1, 12)),
  merged(6, 48, 'CHK-0166', 'Names say what they hold', 'Make it minor in generated clients', 'Nobody edits generated clients by hand.', 'Chen Wei',
    of(4, 18), of(9, 20), { kind: 'severity' }),
  merged(7, 66, 'CHK-0090', 'Money is a decimal', 'Do not raise it for exchange rates', 'A rate is not an amount and needs more digits.', 'Lena Novak',
    of(6, 11), of(1, 13), { layerKind: 'team', repos: ['lumen/payments-api', 'lumen/ledger'], layerRepo: 'lumen/review-layers',
      pullRequestNumber: 41, pullRequestUrl: 'https://github.com/lumen/review-layers/pull/41' }),
  {
    ...base, id: 'rc-u1', status: 'rejected', checkId: 'CHK-0201', checkTitle: 'Errors keep their cause', raised: 12, dismissed: 3,
    createdAt: ago(8 * DAY), summary: 'Do not raise it in catch blocks that log', why: 'Two authors said that the log line is enough.',
    problem: 'Dismissed by Hugo Martin: the caller still loses the cause.',
    disputes: [dispute(583, 'F2', 'The original error is lost', 'ksato', 'Kenji Sato', 'It is in the log.', 9, { won: 'antiphon' })],
  },
  {
    ...base, id: 'rc-u2', status: 'failed', checkId: 'CHK-0142', checkTitle: 'A lock must cover the save', raised: 14, dismissed: 9,
    createdAt: ago(20 * DAY), summary: 'Do not raise it in payout jobs', why: 'One author said that only one job runs at a time.',
    problem: 'Its test missed 2 of 5 real problems, so Antiphon did not open a pull request.', replay: tried(3, 9, 2, 5),
  },
]
