import type { ContextLookupDto, ContextLookupsDto, ReviewDiffCoverageDto } from '../../../api/reviewEngine'
import type { EffectiveCheck, EffectiveConfig, FinalPrompts, PromptChange } from '../../../api/reviewConfig'
import type { PolicyLayerRef, PolicyValue, RiskTier, RunPolicy } from '../../../api/reviewPolicy'
import { ago, seededRun } from './runStorySeed'

/** What the run page's Lookups, Config, Policy and prompt views read for payments-api#612. */

export const RUN = seededRun(612)
const REPO = RUN.subject.repo

// ---------------------------------------------------------------- lookups

const read = (sequence: number, path: string, patch: Partial<ContextLookupDto> = {}): ContextLookupDto => ({
  part: 0, turn: Math.ceil(sequence / 2), sequence, tool: 'read', path, searchPath: null, pattern: null, glob: null, lineStart: null,
  lineEnd: null,
  files: [], kind: 'unchanged', outsidePack: true, alsoBy: [], ...patch,
})
const grep = (sequence: number, pattern: string, files: string[], alsoBy: string[] = []): ContextLookupDto =>
  read(sequence, '', { tool: 'grep', path: null, searchPath: 'src', pattern, glob: '*.cs', files, kind: null, alsoBy })

export const LOOKUPS: ContextLookupsDto = {
  runId: RUN.id,
  summary: {
    lookups: 9, reads: 6, heldReads: 2, changedReads: 1, unchangedReads: 3, greps: 3, globs: 0, repeated: 1, prefetched: 2, prefetchUsed: 1,
  },
  iterations: [
    {
      iteration: 3,
      groups: [
        {
          group: 'security', lookups: 5, outsidePack: 3, turns: 3,
          items: [
            read(1, 'src/Refunds/IdempotencyStore.cs', { kind: 'held', outsidePack: false }),
            grep(2, 'IdempotencyKey', ['src/Api/RefundsController.cs', 'src/Refunds/IdempotencyStore.cs', 'src/Orders/OrderService.cs'],
              ['api-compat']),
            read(3, 'src/Api/MerchantContext.cs', { lineStart: 12, lineEnd: 48 }),
            read(4, 'src/Orders/OrderService.cs', { lineStart: 201, lineEnd: 260 }),
            read(5, 'src/Refunds/RefundService.cs', { kind: 'held', outsidePack: false }),
          ],
          prefetched: [
            { path: 'src/Api/MerchantContext.cs', placement: 'group', decision: 'full', by: 'rule', tokens: 900,
              reason: 'opened by this group in 3 pull requests', opened: true, cited: true, used: true },
            { path: 'src/Clock.cs', placement: 'shared', decision: 'full', by: 'model', tokens: 300,
              reason: 'model chose full for every group', opened: false, cited: false, used: false },
          ],
        },
        {
          group: 'api-compat', lookups: 4, outsidePack: 3, turns: 2,
          items: [
            grep(1, 'IdempotencyKey', [], ['security']),
            read(2, 'openapi.yaml', { lineStart: 1, lineEnd: 30, kind: 'changed' }),
            grep(3, 'RefundCompleted', ['src/Refunds/RefundWebhookPublisher.cs', 'src/Webhooks/Payloads.cs']),
            read(4, 'src/Webhooks/Payloads.cs'),
          ],
        },
      ],
      repeats: [
        { tool: 'grep', path: null, searchPath: 'src', pattern: 'IdempotencyKey', glob: '*.cs', kind: null,
          groups: ['security', 'api-compat'], calls: 2 },
      ],
    },
  ],
}

/** Every changed file was read by some reviewer. */
export const FULL_COVERAGE: ReviewDiffCoverageDto = {
  iteration: 3, changed: 14, whole: 12, headersOnly: 2, opened: 2, unseen: 0, productionUnseen: 0, unseenProduction: [], outlined: 0,
  groups: [
    { groupKey: 'security', whole: 12, opened: 1, relevant: 9, relevantUnseen: 0, unseenPaths: [], packTokens: 24_000, shardTokens: 0 },
    { groupKey: 'api-compat', whole: 12, opened: 1, relevant: 6, relevantUnseen: 0, unseenPaths: [], packTokens: 22_500, shardTokens: 0 },
  ],
  diffBudgetTokens: 60_000, diffTokens: 18_400, packTier: null, changedTokens: 18_400,
  skipped: [], noDiffText: 0, noDiffTextPaths: [], diffSource: null, findingsWithoutDiff: 0, partial: false,
}

/** A change too large for the packs: production files no reviewer read. */
export const PARTIAL_COVERAGE: ReviewDiffCoverageDto = {
  ...FULL_COVERAGE,
  changed: 253, whole: 120, headersOnly: 128, opened: 40, unseen: 71, productionUnseen: 9, outlined: 5,
  unseenProduction: [
    'src/Ledger/DoubleEntryWriter.cs', 'src/Ledger/LedgerReconciler.cs', 'src/Refunds/RefundSettlementJob.cs',
    'src/Refunds/SepaRefundAdapter.cs',
    'src/Refunds/CardRefundAdapter.cs', 'src/Reports/FinanceExport.cs', 'src/Reports/RefundReport.cs', 'src/Webhooks/RetryPolicy.cs',
    'src/Webhooks/Signer.cs',
  ],
  groups: [
    {
      groupKey: 'security', whole: 120, opened: 12, relevant: 18, relevantUnseen: 2,
      unseenPaths: ['src/Webhooks/Signer.cs', 'src/Webhooks/RetryPolicy.cs'],
      packTokens: 31_000, shardTokens: 0,
    },
    {
      groupKey: 'data', whole: 131, opened: 28, relevant: 24, relevantUnseen: 3,
      unseenPaths: ['src/Ledger/DoubleEntryWriter.cs', 'src/Ledger/LedgerReconciler.cs', 'src/Reports/FinanceExport.cs'],
      packTokens: 36_000, shardTokens: 5_500,
    },
  ],
  diffTokens: 59_880, packTier: 40_000, changedTokens: 140_000, partial: true,
  skipped: [{ step: 'related-files', capKey: 'Review:Packs:MaxRelatedFiles', files: 46, cap: 40, paths: ['src/Reports/RefundReport.cs'] }],
  noDiffText: 1, noDiffTextPaths: ['docs/refund-flow.png'], findingsWithoutDiff: 1,
}

// ---------------------------------------------------------------- policy and risk tier

const TEAM = 'team lumen/payments-core@4f1d20aa93be'
const REPO_LAYER = 'repo@2d7b9e0c51aa'
const ORG = 'org lumen/engineering@a0c1f3e2b4d5'

export const RISK_TIER: RiskTier = {
  tier: 'money-movement',
  rank: 4,
  label: {
    name: 'money-movement', reason: 'Code that pays, refunds or settles needs a person from payments-core',
    ref: 'https://wiki.lumen.example/risk-tiers',
  },
  decidedBy: 'paths',
  isDefault: false,
  defaultTier: 'standard',
  files: ['src/Refunds/RefundService.cs', 'src/Refunds/IdempotencyStore.cs', 'src/Refunds/PaymentLock.cs'],
  fileCount: 7,
  countedFiles: 14,
  mix: ['money-movement', 'standard'],
  change: null,
  declarations: [
    { match: ['src/Refunds/**', 'src/Ledger/**'], tier: 'money-movement', source: 'repo', detail: 'repo riskTiers[0]', rank: 4 },
    { match: ['docs/**'], tier: 'docs', source: 'team', detail: 'team riskTiers[2]', rank: 1 },
  ],
  guarded: true,
  applied: true,
  effect: 'needs a human approval and blocks on majors',
}

/** Nothing declared a tier for these files, so the default holds. */
export const DEFAULT_TIER: RiskTier = {
  ...RISK_TIER,
  tier: 'standard', rank: 2, label: { name: 'standard', reason: 'No path rule matched', ref: null }, decidedBy: 'default', isDefault: true,
  files: [], fileCount: 0, mix: ['standard'], declarations: [], guarded: false, applied: false, effect: null,
}

const VALUES: PolicyValue[] = [
  { path: 'approval.blockAtLeast', value: 'major', source: 'tier', detail: 'risk tier money-movement', label: RISK_TIER.label },
  { path: 'approval.humanRequired', value: true, source: 'tier', detail: 'risk tier money-movement', label: RISK_TIER.label },
  { path: 'humanRequiredCategories', value: ['public-api', 'migration'], source: 'team', detail: TEAM },
  { path: 'post[round=1].minSeverity', value: 'minor', source: 'default' },
  { path: 'post[round=1].minConfidence', value: 0.55, source: 'repo', detail: REPO_LAYER },
  { path: 'post[round=3].minSeverity', value: 'major', source: 'default' },
  { path: 'post[round=3].minConfidence', value: 0.8, source: 'default' },
  { path: 'rounds.botOnlyMax', value: 3, source: 'default' },
  { path: 'budget.maxUsdPerRun', value: 12, source: 'instance', detail: 'Review:Policy' },
]

const LAYERS: PolicyLayerRef[] = [
  { layer: 'default', key: 'built-in', applied: true },
  { layer: 'instance', key: 'instance', applied: true, detail: 'Review:Policy' },
  { layer: 'team', key: 'lumen/payments-core', revision: 7, applied: true, detail: TEAM },
  { layer: 'repo', key: REPO, applied: true, detail: REPO_LAYER },
  { layer: 'tier', key: 'money-movement', applied: true, detail: 'risk tier money-movement', label: RISK_TIER.label },
]

const POLICY_HASH = '30cf5b1e8a94c7d0a1f2e3b4c5d60718293a4b5c6d7e8f90a1b2c3d4e5f60718'
const WARNING = `${REPO_LAYER} .antiphon/review/policy.yaml: humanRequiredCategories may only add to the team list; "migration" was kept`

export const RUN_POLICY: RunPolicy = {
  runId: RUN.id, stamped: true, hash: POLICY_HASH, source: 'instance + team r7 + repo + tier', policy: {}, values: VALUES, layers: LAYERS,
  warnings: [WARNING], riskTier: RISK_TIER,
}

// ---------------------------------------------------------------- effective config

const hash = (seed: string) => seed.repeat(Math.ceil(64 / seed.length)).slice(0, 64)

const check = (id: string, title: string, category: string, severity: string, patch: Partial<EffectiveCheck> = {}): EffectiveCheck => ({
  id, title, category, severity, status: 'active', requiresHuman: false, layer: 'system', action: 'default', source: `seed/${id}.md`,
  promptHash: hash('b7'),
  patchedBy: [], fields: [], ...patch,
})

export const CONFIG: EffectiveConfig = {
  mode: 'run', runId: RUN.id, host: 'GitHub', repo: REPO, baseSha: RUN.subject.baseSha,
  changedPaths: ['src/Refunds/RefundService.cs', 'openapi.yaml'],
  team: 'lumen/payments-core', teamReason: `${REPO} is listed under lumen/payments-core`,
  facets: [{ name: 'dotnet', reason: '*.cs changed' }],
  skippedFacets: [{ name: 'react', reason: 'no *.tsx changed' }],
  layers: [
    { label: 'system', kind: 'system', selected: 'built-in defaults' },
    { label: 'instance', kind: 'instance' },
    { label: ORG, kind: 'org', repo: 'lumen/engineering', path: 'review', sha: hash('a0c1f3e2b4d5').slice(0, 40),
      link: 'https://github.com/lumen/engineering/commit/a0c1f3e2b4d5' },
    { label: TEAM, kind: 'team', repo: 'lumen/payments-review', path: '', sha: hash('4f1d20aa93be').slice(0, 40),
      link: 'https://github.com/lumen/payments-review/commit/4f1d20aa93be' },
    { label: REPO_LAYER, kind: 'repo', repo: REPO, path: '.antiphon/review', sha: hash('2d7b9e0c51aa').slice(0, 40) },
  ],
  hashes: { configHash: hash('7be14c09aa31'),
    kinds: { checks: hash('a41c'), prompts: hash('5520'), workflow: hash('9c41'), models: hash('e90b'), policy: POLICY_HASH } },
  recordedConfigHash: hash('7be14c09aa31'),
  recordedKinds: null,
  checks: [
    check('CHK-0142', 'A lock covers the save it guards', 'correctness', 'major'),
    check('CHK-0311', 'Deduplication keys include the tenant', 'security', 'blocker',
      { requiresHuman: true, layer: ORG, action: 'added', guard: `lockChecks CHK-03* by ${ORG}` }),
    check('CHK-0087', 'Migrations keep the old value until readers move', 'data-loss', 'major', {
      layer: TEAM, action: 'patched', patchedBy: [TEAM], fields: [{ field: 'severity', value: 'major', setBy: TEAM }],
    }),
    check('CHK-0219', 'Public contract changes bump the spec version', 'public-api', 'minor', {
      layer: REPO_LAYER, action: 'replaced', replaced: 'seed', source: '.antiphon/review/checks/CHK-0219.md',
      file: `${REPO}:.antiphon/review/checks/CHK-0219.md`,
      link: `https://github.com/${REPO}/blob/main/.antiphon/review/checks/CHK-0219.md`,
    }),
    check('CHK-0033', 'Time comes from TimeProvider', 'tests', 'nit', { status: 'disabled', layer: REPO_LAYER, action: 'disabled' }),
  ],
  checkSources: '3 built-in, 1 org, 1 repo',
  prompts: [
    {
      target: 'reviewer-brief', title: 'Reviewer brief',
      text: 'Review the change against the selected checks.\n- Money moves once: treat a double refund as a blocker.\nDo not flag style.\n',
      segments: [
        { text: 'Review the change against the selected checks.\n', layer: 'built-in', anchor: 'task', patchedBy: [], setBy: 'built-in' },
        { text: '- Money moves once: treat a double refund as a blocker.\n', layer: 'built-in', anchor: 'severity',
          patchedBy: [`append by ${TEAM}`], setBy: TEAM },
        { text: 'Do not flag style.\n', layer: 'built-in', anchor: 'do-not-flag', patchedBy: [], setBy: 'built-in' },
      ],
      layers: [TEAM, 'built-in'],
      patches: [{ target: 'reviewer-brief', layer: TEAM, file: 'prompts/brief.patch.md', op: 'append', anchor: 'severity',
        outcome: 'applied' }],
      conflict: false, lock: 'unlocked', hash: hash('c2'),
    },
  ],
  workflow: {
    name: 'pr-review', hash: hash('9c41'),
    nodes: [
      { id: 'intake', kind: 'Code', run: 'Intake', change: 'default', layer: 'system' },
      { id: 'ledger-check', kind: 'Code', run: 'LedgerInvariant', description: 'Runs the double-entry invariant on the changed postings.',
        change: 'inserted', layer: TEAM },
      { id: 'verify', kind: 'Completion', run: 'VerifyFindings', change: 'default', layer: 'system', guard: `lockNodes verify by ${ORG}` },
      { id: 'human-approve', kind: 'Gate', change: 'default', layer: 'system' },
    ],
    edges: ['intake -> ledger-check', 'ledger-check -> review', 'verify -> publish'],
    notes: [`${TEAM} workflow.yaml applied`],
  },
  models: {
    checks: [
      { checkId: 'CHK-0311', category: 'security', kind: 'tier', name: 'strong', rule: 'category', ruleKey: 'security', setBy: ORG },
      { checkId: 'CHK-0142', category: 'correctness', kind: 'tier', name: 'strong', rule: 'severity', ruleKey: 'major', setBy: 'system' },
      { checkId: 'CHK-0219', category: 'public-api', kind: 'tier', name: 'standard', rule: 'severity', ruleKey: 'minor', setBy: 'system',
        guard: 'minimum tier standard' },
    ],
    rules: [{ section: 'category', key: 'security', route: 'strong', setBy: ORG }],
    groups: [{ key: 'security', tier: 'strong', route: 'opus', checkIds: ['CHK-0311'] },
      { key: 'api-compat', tier: 'standard', route: 'sonnet', checkIds: ['CHK-0219'] }],
    problems: [],
  },
  policy: { hash: POLICY_HASH, source: RUN_POLICY.source, stamped: true, policy: {}, values: VALUES, layers: LAYERS, warnings: [WARNING],
    riskTier: RISK_TIER },
  items: [
    { layer: TEAM, file: 'prompts/brief.patch.md', kind: 'prompt', state: 'unlocked', target: 'reviewer-brief', action: 'applied' },
    { layer: REPO_LAYER, file: 'checks/CHK-0219.md', kind: 'check', state: 'unlocked', target: 'CHK-0219', action: 'applied' },
  ],
  drift: [],
  problems: [],
  guards: {
    rules: [
      { kind: 'checks', rule: 'lockChecks', target: 'CHK-03*', layer: ORG, layerIndex: 2,
        description: 'Security checks cannot be turned off below the org' },
      { kind: 'workflow', rule: 'lockNodes', target: 'verify', layer: ORG, layerIndex: 2, description: 'The verify step always runs' },
    ],
    decisions: [
      {
        kind: 'checks', guard: 'lockChecks CHK-03*', guardLayer: ORG, layer: REPO_LAYER, target: 'CHK-0311', change: 'disable',
        outcome: 'refused',
        message: `${REPO_LAYER} turns off CHK-0311, which ${ORG} locks; the change was refused.`,
      },
    ],
  },
}

// ---------------------------------------------------------------- final prompts

export function promptChange(patch: Partial<PromptChange> = {}): PromptChange {
  return {
    id: 'pc-1', repo: REPO, target: 'reviewer-brief', anchor: 'do-not-flag',
    request: 'stop flagging missing changelog entries on refunds PRs',
    requestedBy: 'asmith', status: 'proposed', costUsd: 0.012, createdAt: ago(12), layerKind: 'repo', layer: REPO_LAYER, layerRepo: REPO,
    filePath: '.antiphon/review/prompts/brief.patch.md', why: 'It is a rule about this repository only',
    patchText: '---\npatches: reviewer-brief\n---\n@append do-not-flag\n- Missing changelog entries are not flagged.\n',
    promptDiff: '@@ line 6 @@\n Do not flag style.\n+- Missing changelog entries are not flagged.\n', promptKey: 'reviewer/security',
    ...patch,
  }
}

export const PROMPTS: FinalPrompts = {
  mode: 'run', runId: RUN.id, host: 'GitHub', repo: REPO, layers: [], problems: [], configHash: CONFIG.hashes.configHash,
  changeRequests: [
    promptChange({
      id: 'pc-0', request: 'treat a double refund as a blocker', requestedBy: 'hmartin', status: 'opened', createdAt: ago(4 * 24 * 60),
      anchor: 'severity',
      pullRequestNumber: 41, pullRequestUrl: 'https://github.com/lumen/payments-review/pull/41', layer: TEAM, layerKind: 'team',
      layerRepo: 'lumen/payments-review',
    }),
  ],
  prompts: [
    {
      key: 'reviewer/security', nodeId: 'reviewer', source: 'call-request', group: 'security', iteration: 3, attempt: 1, model: 'opus',
      transport: 'Seat',
      dialect: 'anthropic-messages', checkIds: ['CHK-0311', 'CHK-0087'], tokens: 24_310, hash: hash('d1'), matchesRequest: true,
      otherCalls: [], problems: [],
      requestUrl: `/api/review-runs/${RUN.id}/executions/e1/artifacts/call-1-request?attempt=1`,
      usage: { inputTokens: 24_310, uncachedInputTokens: 1_200, cacheWriteTokens: 0, cacheReadTokens: 23_110, outputTokens: 1_890 },
      parts: [
        {
          part: 'shared-prefix', cacheBreakpoint: true, tokens: 23_110,
          text:
            'You review lumen/payments-api#612.\n- Money moves once: treat a double refund as a blocker.\n' +
            'Do not flag style.\n[the diff, 14 files]\n',
          sections: [
            { text: 'You review lumen/payments-api#612.\n', kind: 'template-variable', source: 'reviewer brief#task', anchor: 'task',
              target: 'reviewer-brief', patchedBy: [], tokens: 14, guard: 'built-in lock reviewer-brief#task' },
            {
              text: '- Money moves once: treat a double refund as a blocker.\n', kind: 'patch', source: 'reviewer brief#severity',
              anchor: 'severity', target: 'reviewer-brief',
              setBy: TEAM, layer: 'built-in', patchedBy: [`append by ${TEAM}`], tokens: 13,
              file: 'lumen/payments-review:prompts/brief.patch.md',
              link: 'https://github.com/lumen/payments-review/blob/main/prompts/brief.patch.md',
            },
            { text: 'Do not flag style.\n', kind: 'built-in', source: 'reviewer brief#do-not-flag', anchor: 'do-not-flag',
              target: 'reviewer-brief', patchedBy: [], tokens: 5 },
            { text: '[the diff, 14 files]\n', kind: 'generated', source: 'diff', patchedBy: [], tokens: 18_400 },
          ],
        },
        {
          part: 'user-message', cacheBreakpoint: false, tokens: 1_200,
          text: 'Checks for this group: CHK-0311, CHK-0087.\nAnswer with review-findings/1.\n',
          sections: [
            { text: 'Checks for this group: CHK-0311, CHK-0087.\n', kind: 'generated', source: 'group checks', patchedBy: [],
              tokens: 1_150 },
            { text: 'Answer with review-findings/1.\n', kind: 'built-in', source: 'reviewer brief#answer-format', anchor: 'answer-format',
              target: 'reviewer-brief', patchedBy: [], tokens: 50, guard: 'built-in lock reviewer-brief#answer-format' },
          ],
        },
      ],
    },
  ],
}
