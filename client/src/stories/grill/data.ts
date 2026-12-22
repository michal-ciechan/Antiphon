/**
 * The review data every option in the grill pack shows. It is the review fake's payments-api#612 and #618 (features/review/fake/seed.ts),
 * rewritten in the plain words the options propose, so an option can be compared with today's page on the same pull request.
 */

export type Holder = 'you' | 'person' | 'antiphon' | 'stuck' | 'done'

export interface Pr {
  id: string
  title: string
  author: string
  holder: Holder
  /** Who holds it, by name. */
  who: string
  /** What the holder has to do, as a sentence fragment. */
  move: string
  why: string
  wait: string
  late?: boolean
  size: string
  risk: 'low' | 'medium' | 'high'
  open: number
  blockers: number
}

/** The viewer is Hugo Martin: a gate reviewer in payments-core, so the lists hold both decisions and his own work. */
export const PRS: Pr[] = [
  { id: 'payments-api#612', title: 'Refunds: idempotency keys and partial refunds', author: 'Alice Smith', holder: 'you', who: 'You', move: 'Approve or send back', why: 'Three automatic rounds are used up and one blocker is still open', wait: '4h', size: '+412 −96', risk: 'high', open: 5, blockers: 1 },
  { id: 'payments-api#618', title: 'Ledger: reconcile partial refunds nightly', author: 'Chen Wei', holder: 'you', who: 'You', move: 'Settle a dispute', why: 'Chen says one finding is wrong. Antiphon checked twice and stands by it', wait: '1h', size: '+188 −40', risk: 'medium', open: 2, blockers: 0 },
  { id: 'payments-api#609', title: 'Drop legacy settlement_v1 table', author: 'Kenji Sato', holder: 'you', who: 'Your team', move: 'Approve or send back', why: 'It deletes data, so a person has to approve it', wait: '5h', late: true, size: '+12 −640', risk: 'high', open: 0, blockers: 0 },
  { id: 'payments-api#617', title: 'Hotfix: correct VAT rounding on invoices', author: 'Hugo Martin', holder: 'person', who: 'Alice Smith', move: 'Approve or send back', why: 'Hotfixes always need a person', wait: '6h', late: true, size: '+9 −3', risk: 'medium', open: 1, blockers: 0 },
  { id: 'web-portal#2284', title: 'Checkout: persist cart across sessions', author: 'Ines Costa', holder: 'person', who: 'Ines Costa', move: 'Fix 1 blocker and 1 major', why: 'Saved carts have no version number', wait: '2h', size: '+230 −18', risk: 'high', open: 4, blockers: 1 },
  { id: 'antiphon#1839', title: 'Pack builder: ledger rows for related files', author: 'Jonas Weber', holder: 'person', who: 'Jonas Weber', move: 'Fix 1 major', why: 'Rows are written after the pack is sealed', wait: '1d', size: '+96 −20', risk: 'low', open: 3, blockers: 0 },
  { id: 'antiphon#1842', title: 'Review executor: lease-based node scheduling', author: 'Ben Okafor', holder: 'antiphon', who: 'Antiphon', move: 'Reviewing, 2 of 4 reviewers done', why: 'About 6 minutes left', wait: '9m', size: '+540 −210', risk: 'high', open: 0, blockers: 0 },
  { id: 'payments-api#621', title: 'Bump Npgsql from 9.0.3 to 9.0.4', author: 'Renovate for Kenji Sato', holder: 'antiphon', who: 'Antiphon', move: 'Queued, next to start', why: 'Two reviews are ahead of it', wait: '3m', size: '+4 −4', risk: 'low', open: 0, blockers: 0 },
  { id: 'antiphon#1851', title: 'Runner doctor: check agent CLI versions at registration', author: 'Elin Lindqvist', holder: 'stuck', who: 'Nobody', move: 'Start the review again', why: 'A reviewer lost its machine and the review stopped', wait: '40m', size: '+77 −5', risk: 'low', open: 0, blockers: 0 },
  { id: 'web-portal#2292', title: 'Copy: rename "Workspace" to "Project" in navigation', author: 'Farah Haddad', holder: 'done', who: 'Farah Haddad', move: 'Merge when ready', why: 'Approved by Dana Ruiz', wait: '20m', size: '+31 −31', risk: 'low', open: 0, blockers: 0 },
]

export type Weight = 'blocks' | 'fix' | 'consider' | 'noted'

export interface Finding {
  key: string
  title: string
  short: string
  body: string
  file: string
  line: number
  weight: Weight
  severity: 'Blocker' | 'Major' | 'Minor' | 'Nit'
  state: 'open' | 'promised' | 'fixed' | 'dismissed'
  stateText: string
  fix: string
  why?: string
  code: [string, 'same' | 'old' | 'new'][]
}

export const FINDINGS: Finding[] = [
  {
    key: 'F1', title: 'Idempotency key is not scoped to the merchant', short: 'One merchant can receive another merchant’s refund result',
    body: 'Two merchants that send the same Idempotency-Key read each other’s cached response. Merchant B would get Merchant A’s refund id and amount, and B’s refund would never run.',
    file: 'src/Refunds/IdempotencyStore.cs', line: 42, weight: 'blocks', severity: 'Blocker', state: 'open', stateText: 'Open since round 1. Alice has not replied',
    fix: 'var cacheKey = $"refund:{merchant.Id}:{request.IdempotencyKey}";',
    why: 'The same mistake caused incident INC-1873 in June 2025.',
    code: [['var cacheKey = $"refund:{request.OrderId}";', 'old'], ['// dedupe on the client\'s Idempotency-Key header', 'new'], ['var cacheKey = $"refund:{request.IdempotencyKey}";', 'new'], ['var hit = await _cache.GetAsync<RefundResult>(cacheKey);', 'same']],
  },
  {
    key: 'F3', title: 'Over-refund race: the save runs after the payment lock is released', short: 'Two refunds at the same moment can pay out twice',
    body: 'SaveChangesAsync runs after the lock is released. Two partial refunds on one payment can both pass the balance check before either saves.',
    file: 'src/Refunds/RefundService.cs', line: 88, weight: 'fix', severity: 'Major', state: 'open', stateText: 'Open since round 2. Alice has not replied',
    fix: 'Move SaveChangesAsync inside the lock.',
    code: [['using (await _lock.AcquireAsync(refund.PaymentId))', 'new'], ['{', 'new'], ['    refund.Apply(request);', 'new'], ['}', 'new'], ['await _db.SaveChangesAsync(ct);', 'same']],
  },
  {
    key: 'F2', title: 'Migration rewrites amount in place; the minor-unit values are lost', short: 'The database change cannot be undone',
    body: 'The migration converts pence to pounds and drops the original column. A rollback cannot bring it back, and old servers would read pounds as pence.',
    file: 'db/migrations/20261118_partial_refunds.sql', line: 12, weight: 'fix', severity: 'Major', state: 'promised', stateText: 'Alice promised to split it into three steps',
    fix: 'Add a new column, fill it, then switch readers in a later release.',
    code: [['ALTER TABLE refunds ALTER COLUMN amount TYPE numeric(12,2)', 'new'], ['  USING amount_minor / 100.0;', 'new'], ['ALTER TABLE refunds DROP COLUMN amount_minor;', 'new']],
  },
  {
    key: 'F4', title: 'Key TTL (1h) is shorter than the SDK retry window (24h)', short: 'A late retry creates a second refund',
    body: 'The partner SDK retries a failed refund for up to 24 hours, but the key expires after one.',
    file: 'src/Refunds/IdempotencyStore.cs', line: 17, weight: 'fix', severity: 'Major', state: 'fixed', stateText: 'Alice says it is fixed. Not checked yet',
    fix: 'Keep keys for 48 hours.', code: [['private static readonly TimeSpan Ttl = TimeSpan.FromHours(1);', 'new']],
  },
  {
    key: 'F5', title: 'New PartialAmount changes the public refund contract without an OpenAPI version bump', short: 'Partners will not see the new field',
    body: 'Checkout and two partner SDKs generate code from openapi.yaml. The version number has not changed, so they will not pick the field up.',
    file: 'src/Api/Contracts/RefundRequest.cs', line: 23, weight: 'consider', severity: 'Minor', state: 'open', stateText: 'Open since round 2', fix: 'Set info.version to 3.5.0.', code: [['public decimal? PartialAmount { get; init; }', 'new']],
  },
  {
    key: 'F6', title: 'Webhook reports the requested amount, not the settled amount', short: 'Merchants may reconcile the wrong number',
    body: 'The payment provider can settle less than was asked for. The webhook should send the settled amount.',
    file: 'src/Refunds/RefundWebhookPublisher.cs', line: 52, weight: 'consider', severity: 'Minor', state: 'open', stateText: 'Open since round 2', fix: 'Send refund.SettledAmount.', code: [['Amount = request.PartialAmount ?? refund.Amount,', 'new']],
  },
  {
    key: 'F7', title: 'No metric for duplicate-key hits', short: 'You asked for this in round 3',
    body: 'We need refunds_idempotent_replay_total so replays show on the dashboard.',
    file: 'src/Refunds/IdempotencyStore.cs', line: 43, weight: 'consider', severity: 'Minor', state: 'open', stateText: 'You raised it', fix: 'Count each cache hit.', code: [['if (hit is not null) return hit;', 'same']],
  },
  {
    key: 'F9', title: 'Hard-coded 100 assumes two-decimal currencies', short: 'Yen has no decimals',
    body: 'Below the bar for this round, so it was kept here and not posted on GitHub.',
    file: 'src/Refunds/Money.cs', line: 9, weight: 'noted', severity: 'Minor', state: 'open', stateText: 'Not posted', fix: 'Use the currency’s own decimals.', code: [['return minor / 100.0m;', 'new']],
  },
  {
    key: 'F8', title: 'Inject TimeProvider instead of DateTime.UtcNow', short: 'Harder to test',
    body: 'The rest of the service takes TimeProvider, which the tests fake.',
    file: 'src/Refunds/RefundService.cs', line: 112, weight: 'noted', severity: 'Nit', state: 'open', stateText: 'Not posted', fix: 'Pass TimeProvider in.', code: [['refund.RequestedAt = DateTime.UtcNow;', 'new']],
  },
]

export const WEIGHTS: Record<Weight, { label: string; hint: string }> = {
  blocks: { label: 'Blocks approval', hint: 'Someone has to settle these' },
  fix: { label: 'Should be fixed', hint: 'Real problems that do not block on their own' },
  consider: { label: 'Worth a look', hint: 'Advice for the author' },
  noted: { label: 'Kept back', hint: 'Not posted on GitHub: too small or too uncertain' },
}

export interface Reviewer {
  name: string
  looksFor: string
  model: string
  state: 'done' | 'working' | 'waiting' | 'failed'
  now: string
  minutes: number
  found: number
}

/** payments-api#618, round 3, while it runs. */
export const REVIEWERS: Reviewer[] = [
  { name: 'Security', looksFor: 'leaks, permissions, secrets', model: 'opus', state: 'done', now: 'Found nothing new', minutes: 4, found: 0 },
  { name: 'Concurrency', looksFor: 'races, locks, transactions', model: 'opus', state: 'working', now: 'Reading SettlementWindowGuard.cs to see if the nightly job pauses settlement', minutes: 21, found: 0 },
  { name: 'Data', looksFor: 'migrations, lost or wrong data', model: 'sonnet', state: 'done', now: 'Found 1 thing to consider', minutes: 3, found: 1 },
  { name: 'General', looksFor: 'everything else', model: 'sonnet', state: 'done', now: 'Found nothing new', minutes: 3, found: 0 },
]

export const STEPS = [
  { name: 'Read the change', state: 'done', note: '2 files changed since round 2' },
  { name: 'Pick what to check', state: 'done', note: '163 checks considered, 4 reviewers chosen' },
  { name: 'Review', state: 'now', note: '3 of 4 reviewers done' },
  { name: 'Double-check findings', state: 'next', note: 'A second model tries to prove each one wrong' },
  { name: 'Post and decide', state: 'next', note: 'Then it goes to a person, because a dispute is open' },
] as const

export interface Moment {
  at: string
  kind: 'say' | 'tool' | 'find' | 'think' | 'error'
  text: string
  detail?: string
}

/** What the Concurrency reviewer did on payments-api#618. */
export const TRANSCRIPT: Moment[] = [
  { at: '0:00', kind: 'say', text: 'I will check whether refunds can settle while the reconcile job is running.' },
  { at: '0:12', kind: 'tool', text: 'Read RefundReconciler.cs', detail: 'src/Ledger/RefundReconciler.cs, 118 lines' },
  { at: '0:31', kind: 'tool', text: 'Read LedgerTransaction.cs', detail: 'src/Ledger/LedgerTransaction.cs, 64 lines' },
  { at: '0:58', kind: 'think', text: 'The load happens before the transaction opens. That matters only if settlement can run at the same time.' },
  { at: '1:20', kind: 'tool', text: 'Searched for SettlementWindowGuard', detail: '3 matches in 2 files' },
  { at: '1:44', kind: 'error', text: 'Could not open Jobs/NightlySchedule.cs', detail: 'File not found at this commit. It moved to src/Jobs/Schedules/Nightly.cs' },
  { at: '2:02', kind: 'tool', text: 'Read Nightly.cs', detail: 'src/Jobs/Schedules/Nightly.cs, 41 lines' },
  { at: '2:40', kind: 'find', text: 'The nightly job never registers the guard, so settlement is not paused.', detail: 'src/Jobs/Schedules/Nightly.cs:27. This answers the point Chen made in the dispute.' },
  { at: '3:15', kind: 'say', text: 'The finding stands: a refund that settles during the job is counted twice on the next run.' },
]

export const HISTORY = [
  { when: 'Friday', title: 'Round 1', text: 'Antiphon found 5 problems. One blocks approval: refund results can leak between merchants.' },
  { when: 'Sunday', title: 'Alice pushed a fix', text: 'It fixed 1 problem. Alice promised to fix another and dismissed one. The blocker is still there.' },
  { when: 'Sunday', title: 'Round 2', text: 'Three new problems, including a possible double refund.' },
  { when: 'Yesterday', title: 'Round 3', text: 'Two more. That was the last automatic round.' },
  { when: '4 hours ago', title: 'Passed to a person', text: 'Hugo Martin was picked as an owner of this code.' },
]
