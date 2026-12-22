import { prLabel } from '../../../shared/prLinks'
import { ago, seededRun } from '../run/runStorySeed'
import type {
  DeckDetail, DeckGeneration, DeckHunk, DeckKindState, DeckList, DeckNodeState, DeckRef, DeckStory, DeckSummary, DeckText,
} from './deckApi'

/** The explainer deck of payments-api#612 (idempotency keys and partial refunds): five slides over three real-looking hunks. */

export const DECK_RUN = seededRun(612)
const subject = DECK_RUN.subject

const said = (text: string, label: DeckText['label'] = 'verified'): DeckText => ({ text, label })
const at = (path: string, line: number, inDiff = true): DeckRef => ({ path, line, inDiff })

const HUNKS: DeckHunk[] = [
  {
    id: 'h1', path: 'src/Refunds/IdempotencyStore.cs', header: 'public sealed class IdempotencyStore', oldStart: 39, oldLines: 5,
    newStart: 39, newLines: 6,
    lines: [
      { kind: 'ctx', old: 39, new: 39, text: 'public async Task<RefundResult?> TryGetAsync(Merchant merchant, RefundRequest request)' },
      { kind: 'ctx', old: 40, new: 40, text: '{' },
      { kind: 'del', old: 41, text: '    var cacheKey = $"refund:{request.OrderId}";' },
      { kind: 'add', new: 41, text: "    // dedupe on the client's Idempotency-Key header" },
      { kind: 'add', new: 42, text: '    var cacheKey = $"refund:{request.IdempotencyKey}";' },
      { kind: 'ctx', old: 42, new: 43, text: '    var hit = await _cache.GetAsync<RefundResult>(cacheKey);' },
      { kind: 'ctx', old: 43, new: 44, text: '    return hit;' },
    ],
  },
  {
    id: 'h2', path: 'src/Refunds/RefundService.cs', header: 'public async Task<RefundResult> RefundAsync', oldStart: 85, oldLines: 5,
    newStart: 85, newLines: 8,
    lines: [
      { kind: 'ctx', old: 85, new: 85, text: 'var remaining = refund.Payment.Amount - refund.Payment.RefundedAmount;' },
      { kind: 'ctx', old: 86, new: 86, text: 'if (request.PartialAmount > remaining) throw new OverRefundException(remaining);' },
      { kind: 'del', old: 87, text: 'refund.Apply(request);' },
      { kind: 'add', new: 87, text: 'using (await _lock.AcquireAsync(refund.PaymentId))' },
      { kind: 'add', new: 88, text: '{' },
      { kind: 'add', new: 89, text: '    refund.Apply(request);' },
      { kind: 'add', new: 90, text: '}' },
      { kind: 'ctx', old: 88, new: 91, text: 'await _db.SaveChangesAsync(ct);' },
    ],
  },
]

const node = (id: string, label: string, state: DeckNodeState, ref?: DeckRef, hunks: string[] = []) =>
  ({ id, label, state, hunks, ref, symbol: label, provenance: 'read from the code' })

const STORY: DeckStory = {
  version: 1,
  pr: {
    host: 'GitHub', repo: subject.repo, number: subject.prNumber, title: subject.title, baseSha: subject.baseSha, headSha: subject.headSha,
    author: 'asmith', url: subject.url, chips: [{ label: 'public API', tone: 'warn' }, { label: 'migration', tone: 'risk' }],
  },
  slides: [
    {
      kicker: 'The change', title: 'A refund can now be partial, and retrying one is safe', layout: 'single',
      columns: [[
        {
          type: 'summary',
          headline: said('Refunds take an amount and an Idempotency-Key header.'),
          why: said('Support refunds shipping costs by hand today, and a timed-out retry can pay a customer twice.', 'documented'),
          points: [
            said('A repeated key returns the first answer instead of refunding again.'),
            said('Partial refunds are checked against what is left on the payment.'),
            said('The webhook now reports the partial amount.', 'inferred'),
          ],
          totals: { files: 14, productionAdded: 312, productionRemoved: 48, testAdded: 206, testRemoved: 0 },
          risk: { level: 'high', reason: said('It moves money and rewrites a column that cannot be restored by a rollback.') },
        },
      ]],
    },
    {
      kicker: 'Call path', title: 'One lock now sits between the balance check and the save', layout: 'two',
      columns: [
        [{
          type: 'flow', id: 'refund', title: 'A partial refund',
          nodes: [
            node('api', 'RefundsController.Post', 'same', at('src/Api/RefundsController.cs', 44, false)),
            node('store', 'IdempotencyStore.TryGet', 'changed', at('src/Refunds/IdempotencyStore.cs', 42), ['h1']),
            node('service', 'RefundService.Refund', 'changed', at('src/Refunds/RefundService.cs', 87), ['h2']),
            node('lock', 'PaymentLock.Acquire', 'added', at('src/Refunds/PaymentLock.cs', 12)),
            node('psp', 'PspClient.Refund', 'same', at('src/Psp/PspClient.cs', 90, false)),
          ],
          edges: [
            { from: 'api', to: 'store', state: 'same' },
            { from: 'store', to: 'service', state: 'same' },
            { from: 'service', to: 'lock', state: 'added' },
            { from: 'service', to: 'psp', state: 'same' },
          ],
        }],
        [
          { type: 'hunk', hunk: 'h2', note: said('The save is outside the lock: see question 1.') },
          { type: 'hunk', hunk: 'h1' },
        ],
      ],
    },
    {
      kicker: 'Questions', title: 'Two things to settle before approving', layout: 'single',
      columns: [[
        {
          type: 'question', level: 'major', body: said('Two partial refunds at the same time can both pass the balance check.'),
          ask: 'Should the save move inside the lock, or does something else stop the second one?',
          refs: [at('src/Refunds/RefundService.cs', 91)], source: 'finding F3', checkId: 'CHK-0142',
        },
        {
          type: 'question', level: 'blocker', body: said('The cache key does not include the merchant.'),
          ask: 'Can two merchants send the same key?', refs: [at('src/Refunds/IdempotencyStore.cs', 42)], source: 'finding F1',
          checkId: 'CHK-0311',
        },
      ]],
    },
    {
      kicker: 'Test plan', title: 'Unit tests cover the amounts, nothing covers two refunds at once', layout: 'single',
      columns: [[
        {
          type: 'tests',
          rows: [
            { layer: 'unit', status: 'in-pr', name: 'Partial refund leaves the remainder',
              ref: at('tests/Refunds/RefundServiceTests.cs', 88) },
            { layer: 'integration', status: 'missing', name: 'Two partial refunds at once', detail: 'Finding F3 depends on it' },
            { layer: 'manual', status: 'documented', name: 'Refund a SEPA payment in the PSP sandbox' },
            { layer: 'post-release', status: 'inferred', name: 'Watch refunds_total by outcome for a day' },
          ],
        },
      ]],
    },
    {
      kicker: 'Rollout', title: 'The migration has to go first and cannot be undone', layout: 'single',
      columns: [[
        {
          type: 'plan',
          steps: [
            said('Run the migration in a quiet hour: it rewrites refunds.amount.', 'documented'),
            said('Deploy the API behind the partial-refunds flag.', 'inferred'),
            said('Turn the flag on for one merchant, then all of them.', 'missing'),
          ],
        },
      ]],
    },
  ],
}

export function deckSummary(patch: Partial<DeckSummary> = {}): DeckSummary {
  const id = patch.id ?? '5eed00d0-0000-4000-8000-000000000001'
  return {
    id, runId: DECK_RUN.id, repo: subject.repo, prNumber: subject.prNumber, headSha: subject.headSha, iteration: 3, kind: 'reviewer',
    title: prLabel(subject.repo, subject.prNumber, false), source: 'lazy', createdBy: 'hmartin', slides: STORY.slides.length, model: 'sonnet',
    costUsd: 0.0412,
    inputTokens: 31_800, outputTokens: 2_900, regenerationCostUsd: 0, totalCostUsd: 0.0412, createdAt: ago(35), currentRun: true,
    stale: false,
    standalonePath: `/reviews/${DECK_RUN.id}/decks/${id}`, downloadPath: `/api/review-runs/${DECK_RUN.id}/decks/${id}/download`, ...patch,
  }
}

const GENERATION: DeckGeneration = {
  mode: 'lazy', source: 'default', set: false, policyMode: 'lazy', policySource: 'default', userPreference: null,
}

const kind = (name: string, label: string, scope: DeckKindState['scope'], state: DeckKindState['state'], description: string,
  currentDeckId: string | null = null): DeckKindState => ({
  kind: name, label, scope, outline: ['The change', 'Call path', 'Questions', 'Test plan', 'Rollout'], description, state, currentDeckId,
  generation: GENERATION, promptVersion: 'deck/4', openPath: null,
})

export function deckList(decks: DeckSummary[], patch: Partial<DeckList> = {}): DeckList {
  const current = decks.find((d) => !d.stale)?.id ?? null
  return {
    runId: DECK_RUN.id, decks, generation: GENERATION, headSha: subject.headSha, promptVersion: 'deck/4',
    state: current ? 'ready' : decks.length ? 'stale' : 'none', currentDeckId: current, estimatedCostUsd: 0.04, incremental: true,
    budgetChars: 120_000,
    kinds: [
      kind('reviewer', 'Reviewer deck', 'pr', current ? 'ready' : 'none', 'What changed and what to ask, for the person approving',
        current),
      kind('release', 'Release deck', 'pr', 'none', 'Rollout, rollback and what to watch'),
      kind('linked', 'Linked change', 'multi', 'none', 'One deck over several pull requests that ship together'),
    ],
    ...patch,
  }
}

export function deckDetail(deck: DeckSummary, story: Partial<DeckStory> = {}): DeckDetail {
  return {
    deck,
    story: { ...STORY, ...story },
    hunks: {
      version: 1, headSha: deck.headSha,
      files: [
        { path: 'src/Refunds/IdempotencyStore.cs', status: 'modified', additions: 22, deletions: 4, anchor: 'f1', kind: 'production' },
        { path: 'src/Refunds/RefundService.cs', status: 'modified', additions: 61, deletions: 12, anchor: 'f2', kind: 'production' },
        { path: 'src/Refunds/PaymentLock.cs', status: 'added', additions: 38, deletions: 0, anchor: 'f3', kind: 'production' },
      ],
      hunks: HUNKS,
    },
    problems: [],
    slideVersions: [],
  }
}
