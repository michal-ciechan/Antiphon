import type {
  DroppedFindingDto,
  FindingAction,
  FindingEventDto,
  ReplyIntentDto,
  ReviewFindingDto,
  ReviewFindingFixCheckDto,
  ReviewShadowCheckDto,
  ReviewShadowFindingDto,
} from '../../../../api/reviewEngine'
import { ago, seededFinding, seededFindings } from '../runStorySeed'

/** Findings of payments-api#612 and #618 in the states a person answers them in, for the finding stories. */

let eventCount = 0

export function event(action: FindingAction, login: string, name: string | null, minutesAgo: number, text: string | null,
  patch: Partial<FindingEventDto> = {}): FindingEventDto {
  eventCount += 1
  return {
    id: `5eed0004-0000-4000-8000-${String(eventCount).padStart(12, '0')}`,
    action,
    actorLogin: login,
    actorDisplayName: name,
    reasonCategory: null,
    scope: null,
    text,
    syncState: 'Synced',
    createdAt: ago(minutesAgo),
    ...patch,
  }
}

export function intent(outcome: ReplyIntentDto['outcome'], patch: Partial<ReplyIntentDto> = {}): ReplyIntentDto {
  return {
    outcome,
    standingInstruction: false,
    confidence: 0.91,
    instruction: null,
    scope: null,
    scopePath: null,
    classifier: 'model',
    ...patch,
  }
}

export function fixCheck(patch: Partial<ReviewFindingFixCheckDto> = {}): ReviewFindingFixCheckDto {
  return {
    verdict: 'fixed',
    leaning: null,
    confidence: 0.94,
    threshold: 0.8,
    commit: '3b81f0d92ac4',
    citation: 'src/Refunds/RefundService.cs:90',
    head: '3b81f0d92ac4',
    detail: 'The save now runs inside the lock.',
    excerpt: [
      '@@ -88,6 +88,7 @@ public async Task<RefundResult> RefundAsync(...)',
      '         using (await _lock.AcquireAsync(refund.PaymentId))',
      '         {',
      '             refund.Apply(request);',
      '+            await _db.SaveChangesAsync(ct);',
      '         }',
      '-        await _db.SaveChangesAsync(ct);',
    ].join('\n'),
    checkedAt: ago(26),
    decision: null,
    decidedBy: null,
    decidedAt: null,
    canDecide: false,
    ...patch,
  }
}

const lockRace = seededFinding(612, 'F3')

/** The author said the reviewer is wrong, the adjudicator held, and a person has yet to rule. */
export const DISPUTED: ReviewFindingDto = {
  ...lockRace,
  status: 'Disputed',
  events: [
    event('Dispute', 'asmith', 'Alice Smith', 190,
      'The refunds table has a row version, so the second save fails with a concurrency error. No double refund.', {
      reasonCategory: 'FalsePositive',
      intent: intent('FalsePositive'),
    }),
    event('Reply', 'antiphon[bot]', 'Antiphon', 186,
      'Held. `RefundConfiguration` maps no concurrency token: `Version` is a plain column, so both saves succeed.'),
    event('Dispute', 'asmith', 'Alice Smith', 95,
      'It is set by the `ConfigureConventions` override in `PaymentsDbContext`, not per entity.', {
      intent: intent('FalsePositive', { confidence: 0.86 }),
    }),
    event('Reply', 'antiphon[bot]', 'Antiphon', 92, 'Held again, escalated to payments-core for a ruling.'),
  ],
}

/** A thread where every reply was read as something different, one of them corrected by a person. */
export const BUSY_THREAD: ReviewFindingDto = {
  ...seededFinding(612, 'F5'),
  events: [
    event('Question', 'ksato', 'Kenji Sato', 2 * 24 * 60, 'Which partner SDKs regenerate on every publish, and which pin a version?',
      { intent: intent('Question') }),
    event('Reply', 'antiphon[bot]', 'Antiphon', 2 * 24 * 60 - 3,
      'web-portal regenerates nightly. The two partner SDKs pin `info.version`, so they miss the field.'),
    event('Reply', 'hmartin', 'Hugo Martin', 26 * 60,
      'We never bump the spec for additive fields in this repo. Please stop raising it here.', {
      intent: intent('StandingInstruction', {
        standingInstruction: true,
        instruction: 'Additive fields do not need an OpenAPI version bump.',
        scope: 'Path',
        scopePath: 'src/Api/Contracts/**',
        classifier: 'user',
        correctedBy: 'hmartin',
        correctedAt: ago(25 * 60),
        classified: intent('ByDesign', { confidence: 0.55 }),
      }),
    }),
    event('Defer', 'asmith', 'Alice Smith', 5 * 60,
      'Moving the version bump to the 3.5.0 release PR, together with the changelog entry and the SDK release notes.', {
      reasonCategory: 'FixLater',
      intent: intent('Deferred'),
    }),
    event('Reply', 'druiz', 'Dana Ruiz', 40, 'Checkout reads the generated client, so we need it before the freeze.', {
      viaByoa: true,
      intent: intent('WrongDirection', { confidence: null, classifier: 'regex' }),
    }),
  ],
  status: 'Deferred',
}

/** The reply was saved in Antiphon and GitHub refused it. */
export const SYNC_FAILED: ReviewFindingDto = {
  ...seededFinding(612, 'F4'),
  syncState: 'Failed',
  syncIssue: {
    operation: 'resolve',
    kind: 'Rejected',
    message: 'Resource not accessible by integration (403)',
    attempts: 3,
    attemptedAt: ago(9),
    nextAttemptAt: null,
  },
}

export const DROPPED: DroppedFindingDto[] = [
  {
    iteration: 3,
    stage: 'verify',
    group: 'correctness',
    checkId: 'CHK-0142',
    filePath: 'src/Refunds/RefundService.cs',
    line: 71,
    anchor: 'var payment = await _db.Payments.FindAsync(request.PaymentId);',
    title: 'Payment is read without a tenant filter',
    severity: 'major',
    confidence: 0.78,
    verifierProbability: 0.12,
    reason: 'disproved by the verifier (p=0.12)',
    verification: {
      facts: 0.12,
      worth: 0.88,
      factsReason: 'PaymentsDbContext applies a global merchant filter to Payments',
      worthReason: 'A cross-tenant read would matter',
    },
  },
  {
    iteration: 3,
    stage: 'collate',
    group: 'public-api',
    checkId: 'CHK-0219',
    filePath: 'src/Api/Contracts/RefundRequest.cs',
    line: 23,
    anchor: 'public decimal? PartialAmount { get; init; }',
    title: 'Contract change is missing from the changelog',
    severity: 'minor',
    confidence: 0.61,
    verifierProbability: null,
    reason: 'duplicate of F5 from the same reviewer group',
  },
  {
    iteration: 1,
    stage: 'collate',
    group: 'tests',
    checkId: 'CHK-0033',
    filePath: 'tests/Refunds/RefundServiceTests.cs',
    line: null,
    anchor: 'await Task.Delay(1500);',
    title: null,
    severity: 'nit',
    confidence: 0.4,
    verifierProbability: null,
    reason: 'the anchor is not in the reviewed commit',
  },
]

export const SHADOW_FINDINGS: ReviewShadowFindingDto[] = [
  {
    iteration: 3,
    group: 'shadow-concurrency',
    checkId: 'LEARN-0007',
    severity: 'major',
    confidence: 0.83,
    filePath: 'src/Refunds/RefundService.cs',
    line: 88,
    inDiff: true,
    anchor: 'using (await _lock.AcquireAsync(refund.PaymentId))',
    title: 'The lock is keyed by payment while the balance is per order',
    body: 'Two payments on one order share a remaining balance, so a per-payment lock does not serialise their refunds.',
    suggestion: 'using (await _lock.AcquireAsync(refund.OrderId))',
    note: null,
  },
]

export const SHADOW_CHECKS: ReviewShadowCheckDto[] = [
  { iteration: 3, group: 'shadow-concurrency', checkId: 'LEARN-0007', status: 'finding', detail: null },
  { iteration: 3, group: 'shadow-concurrency', checkId: 'LEARN-0011', status: 'pass', detail: 'Every retry has a bounded delay' },
  { iteration: 3, group: 'shadow-api', checkId: 'LEARN-0012', status: 'unverified', detail: 'The reviewer ran out of turns' },
]

/** What goes wrong and what in the code causes it, apart. */
const EXPLAINED: Record<string, { harm: string; fault: string }> = {
  F1: {
    harm: "Merchant B gets Merchant A's refund id and amount back, and **B's refund never runs**. "
      + "Likely, not theoretical: client SDKs default the key to the order number.",
    fault: 'The cache key is built from `Idempotency-Key` alone (line 42). It leaves out the merchant, so two merchants share one entry.',
  },
  F3: {
    harm: '**A payment can be refunded twice** when two partial refunds arrive at the same moment.',
    fault: '`SaveChangesAsync` runs after the `using` block has released the lock (line 92), '
      + 'so both requests can pass the balance check before either saves.',
  },
  F5: {
    harm: 'Checkout and two partner SDKs **will not see the new field**, and the changelog will miss it.',
    fault: '`PartialAmount` is new in the contract, but `info.version` in `openapi.yaml` is still 3.4.0.',
  },
  F6: {
    harm: 'Merchants **reconcile against the wrong number** when the PSP settles less than was asked (fees, FX rounding).',
    fault: '`RefundCompleted` is published with `request.PartialAmount`. It should carry `refund.SettledAmount`.',
  },
}

export const explained = <T extends ReviewFindingDto>(f: T): T => ({ ...f, ...EXPLAINED[f.key] })

/** Every finding of payments-api#612, with the lock race disputed twice by the author and the version bump disputed once. */
export const REFUND_FINDINGS: ReviewFindingDto[] = seededFindings(612).map((f) =>
  explained(f.key === 'F3' ? DISPUTED : f.key === 'F5' ? {
    ...f,
    status: 'Disputed',
    authorMaySettle: true,
    events: [
      event('Dispute', 'asmith', 'Alice Smith', 160,
        'Additive fields do not need a version bump in this repo. We bump once per release.', {
        reasonCategory: 'ByDesign', intent: intent('ByDesign'),
      }),
      event('Reply', 'antiphon[bot]', 'Antiphon', 157, 'Held. The two partner SDKs pin `info.version`, so they miss the field until it changes.'),
    ],
  } : f))

/** Someone asked the coding agent for the fix, and nothing has been pushed since (GitHub #383). */
export const FIX_REQUESTED: ReviewFindingDto = {
  ...lockRace,
  fixRequest: { by: 'Alice Smith', from: 'agentbot[bot]', at: ago(40) },
  events: [
    event('Reply', 'alice-s', 'Alice Smith', 40, '@agentbot fix this', { intent: intent('Requested', { classifier: 'regex', confidence: null,
      note: 'Asks @agentbot to make the change.' }) }),
    event('Reply', 'agentbot[bot]', null, 39, 'I am working on this request.', { intent: intent('Requested', { classifier: 'regex', confidence: null,
      note: '@agentbot[bot] says it is working on the change.' }) }),
  ],
}

/** The author fixed one half and said so; the finding stays open for the rest (GitHub #384). */
export const PARTLY_FIXED: ReviewFindingDto = {
  ...lockRace,
  partlyFixed: true,
  remaining: 'The nightly settlement job still saves after the lock is released.',
  fixCheck: fixCheck({ verdict: 'unverified', leaning: 'partly', confidence: 0.49, canDecide: true }),
  events: [
    event('Reply', 'alice-s', 'Alice Smith', 40,
      'Partly fixed: the API path now saves inside the lock. The nightly settlement job still saves after the lock is released.',
      { intent: intent('PartlyFixed', { note: 'Left open: The nightly settlement job still saves after the lock is released.' }) }),
  ],
}
