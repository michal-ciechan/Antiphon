import { MantineProvider } from '@mantine/core'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { render, screen, within } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import type { NodeExecutionDto, WorkflowNodeDto } from '../../../../api/reviewEngine'
import { botApproval, candidateDecision, humanRequiredApproval, noHumanApproval } from '../../fake/nodeDecisionFixture'
import { NodeSidePanel } from './NodeSidePanel'
import { renderWithProviders, userEvent } from '../../../../test/utils'

const def: WorkflowNodeDto = { id: 'categorise', kind: 'Decision', run: 'Categorise', description: 'Categorise the change.', params: {} }

function execution(overrides: Partial<NodeExecutionDto> = {}): NodeExecutionDto {
  return {
    id: 'execution-1',
    nodeId: def.id,
    iteration: 1,
    kind: def.kind,
    status: 'Succeeded',
    itemKey: null,
    outcome: 'bugfix',
    provider: null,
    model: null,
    transport: null,
    inputTokens: 0,
    outputTokens: 0,
    costUsd: 0,
    startedAt: null,
    completedAt: null,
    summary: 'categorised',
    ...overrides,
  }
}

function renderPanel(...execs: NodeExecutionDto[]) {
  return renderFor(def, ...execs)
}

function renderFor(node: WorkflowNodeDto, ...execs: NodeExecutionDto[]) {
  return render(
    <MantineProvider forceColorScheme="dark">
      <NodeSidePanel def={node} execs={execs} iteration={1} now={0} policyPending={false} policyUnavailable={false} />
    </MantineProvider>,
  )
}

describe('NodeSidePanel decision fields (GH-61)', () => {
  it('renders the change kind, six scores, categories and selected checks of a decision execution', () => {
    renderPanel(
      execution({
        decision: {
          changeKind: 'bugfix',
          scores: { reach: 2, externalContract: 4, data: 1, rollbackAtRelease: 3, reversalAfterMonths: 5, exposure: 2 },
          categories: ['bugfix', 'external-contract'],
          selectedChecks: null,
        },
      }),
      execution({
        id: 'execution-2',
        iteration: 2,
        summary: null,
        decision: { changeKind: null, scores: null, categories: null, selectedChecks: [{ id: 'sec-01', title: 'Validate input', layer: 'source prompts@c0ffee00c0ff' }, { id: 'perf-02', title: null }, { id: 'ACME-0001', title: null, layer: 'instance', derivedFrom: 'review-skill@111111111111' }] },
      }),
    )

    const [categorised, selected] = screen.getAllByRole('group', { name: 'Decision fields' })
    expect(within(categorised).getByText('bugfix', { selector: '[data-field="change-kind"]' })).toBeTruthy()
    const scores = within(categorised).getByRole('table', { name: 'Scores' })
    const cells = within(scores).getAllByRole('row').map((row) => row.textContent)
    expect(cells).toEqual(['Reach2', 'External contract4', 'Data1', 'Rollback at release3', 'Reversal after months5', 'Exposure2'])
    expect(within(within(categorised).getByRole('list', { name: 'Categories' })).getAllByRole('listitem').map((li) => li.textContent))
      .toEqual(['bugfix', 'external-contract'])
    expect(within(categorised).queryByRole('list', { name: 'Selected checks' })).toBeNull()

    expect(within(selected).queryByRole('table', { name: 'Scores' })).toBeNull()
    expect(within(within(selected).getByRole('list', { name: 'Selected checks' })).getAllByRole('listitem').map((li) => li.textContent))
      .toEqual(['sec-01 · Validate input (source prompts@c0ffee00c0ff)', 'perf-02', 'ACME-0001 (instance) · from review-skill@111111111111'])
  })

  it('shows the final answer and the confidence that triggered escalation', () => {
    renderPanel(execution({
      summary: null,
      decision: {
        changeKind: null, scores: null, categories: null, selectedChecks: null,
        answers: [{
          question: 'reach', value: 'A few', confidence: 0.9, probabilities: { 'A few': 0.9 },
          provider: 'strong', model: 'strong-v1', refused: false, threshold: 0.8, escalated: true,
          escalations: [{ fromProvider: 'cheap', toProvider: 'strong', confidence: 0.55, threshold: 0.7 }],
        }],
      },
    }))

    const answers = within(screen.getByRole('list', { name: 'Decision answers' }))
    expect(answers.getByText('reach')).toBeTruthy()
    expect(answers.getByText('strong / strong-v1')).toBeTruthy()
    expect(answers.getByText('A few 90%')).toBeTruthy()
    expect(answers.getByText('cheap → strong · Confidence 55% · Threshold 70%')).toBeTruthy()
  })

  it('shows every sample of a multi-sample answer, the aggregate and the flip (GitHub #156)', () => {
    const { container } = renderPanel(execution({
      summary: null,
      decision: {
        changeKind: null, scores: null, categories: null, selectedChecks: null,
        answers: [{
          question: 'reversal_after_months', value: 'Hard', confidence: 0.7, provider: 'jev', model: 'jev-1', refused: false,
          threshold: 0.6, escalated: false, escalations: [],
          sampling: {
            aggregate: 'max', aggregateValue: '4', flipped: true, spread: 1, varianceThreshold: null, highVariance: false,
            samples: [
              { sample: 0, value: 'Moderate', score: 3, refused: false, provider: 'jev' },
              { sample: 1, value: 'Hard', score: 4, refused: false, provider: 'jev' },
              { sample: 2, value: null, score: null, refused: true, provider: 'jev' },
            ],
          },
        }],
      },
    }))

    expect(container.querySelector('[data-field="samples"]')?.textContent).toBe('Samples (max): 3 · 4 · refused → 4 · flipped')
  })

  it('shows the gate margin, the uncertainty and where a high-variance answer went (GitHub #156 follow-up)', () => {
    const { container } = renderPanel(execution({
      summary: null,
      decision: {
        changeKind: null, scores: null, categories: null, selectedChecks: null,
        answers: [{
          question: 'external_contract', value: 'no', confidence: 0.6, probabilities: { yes: 0.6, no: 0.4 }, provider: 'jev', model: 'jev-1',
          refused: false, threshold: 0.6, escalated: false, escalations: [],
          sampling: {
            aggregate: 'majority', aggregateValue: '3', flipped: true, spread: 1, varianceThreshold: 0, highVariance: true,
            firstEntry: true, route: 'human', routeOutcome: 'a person decides (VarianceRoute: human)',
            samples: [
              { sample: 0, value: 'no', score: 3, refused: false, provider: 'jev' },
              { sample: 1, value: 'yes', score: 4, refused: false, provider: 'jev' },
            ],
          },
          margin: {
            gate: 'HumanRequiredExternalContractAtLeast 4', probability: 0.6, cutoff: 0.625, distance: -0.025, margin: 0.05,
            uncertain: true, route: 'human', outcome: 'a person decides',
          },
        }],
      },
    }))

    expect(container.querySelector('[data-field="samples"]')?.textContent)
      .toBe('Samples (majority): 3 · 4 → 3 · flipped · spread 1 > 0 · first entry only · a person decides (VarianceRoute: human)')
    expect(container.querySelector('[data-field="gate-margin"]')?.textContent)
      .toBe('Gate HumanRequiredExternalContractAtLeast 4: p 0.6 vs cut-off 0.625 (-0.025) · uncertain (margin 0.05) · a person decides')
  })

  it('shows why a completion step fell back to the next chain entry (GitHub #151)', () => {
    renderPanel(execution({
      summary: null,
      decision: {
        changeKind: null, scores: null, categories: null, selectedChecks: null,
        answers: [{
          question: 'facts_c1', value: '0.9', confidence: 0.8, provider: 'strong', model: 'strong-v1', refused: false,
          threshold: null, escalated: true,
          escalations: [{ fromProvider: 'cheap', toProvider: 'strong', confidence: null, threshold: null, reason: 'not a decision-response/1.0 (ABF001)' }],
        }],
      },
    }))

    const answers = within(screen.getByRole('list', { name: 'Decision answers' }))
    expect(answers.getByText('cheap → strong · not a decision-response/1.0 (ABF001)')).toBeTruthy()
  })

  it('renders nothing extra for executions without decision fields', () => {
    renderPanel(
      execution({ decision: null }),
      execution({ id: 'legacy', iteration: 2, summary: 'legacy summary' }),
      execution({ id: 'empty', iteration: 3, summary: null, decision: { changeKind: null, scores: null, categories: [], selectedChecks: [] } }),
    )

    expect(screen.queryAllByRole('group', { name: 'Decision fields' })).toHaveLength(0)
    expect(screen.queryByRole('table', { name: 'Scores' })).toBeNull()
    expect(screen.getByText('legacy summary')).toBeTruthy()
  })

  it("shows each candidate's probability, reason and a rejected check", () => {
    const { container } = renderPanel(execution({
      summary: null,
      decision: candidateDecision,
    }))

    const list = screen.queryByRole('list', { name: 'Check selection' })
    expect(list).not.toBeNull()
    if (list === null) return
    const items = within(list).getAllByRole('listitem').map((item) => item.textContent ?? '')
    expect(items).toHaveLength(3)
    expect(items[0]).toContain('sec-01')
    expect(items[0]).toContain('selected')
    expect(items[0]).toContain('p 90%')
    expect(items[0]).toContain('touches parsing')
    expect(items[1]).toContain('perf-02')
    expect(items[1]).toContain('not selected')
    expect(items[1]).not.toContain('shadow')
    expect(items[2]).toContain('shadow-01')
    expect(items[2]).toContain('shadow selected')
    expect(container.querySelector('img')).toBeNull()
    expect(container.textContent).toContain('<img src=x onerror=alert(1)>')
    expect(screen.getByText('1 more rejected checks are on the execution output')).toBeTruthy()
  })
})

describe('NodeSidePanel approval rationale (GitHub #117)', () => {
  const approvalDef: WorkflowNodeDto = { id: 'needs-human-approval', kind: 'Code', run: 'NeedsHumanApproval', description: 'Must a human approve?', params: {} }

  it('shows the rationale, each fact with its source, and a failed source note', () => {
    renderFor(approvalDef, execution({
      nodeId: approvalDef.id,
      kind: 'Code',
      outcome: 'no',
      summary: null,
      approval: {
        rationale: 'Simple production image bump of a risk category C application.',
        facts: [
          { key: 'env', values: ['production'], source: 'path' },
          { key: 'app.riskCategory', values: ['C'], source: 'static' },
        ],
        factNotes: ['facts source catalog failed: timeout'],
      },
    }))

    const group = screen.getByRole('group', { name: 'Approval rationale' })
    expect(within(group).getByText('Simple production image bump of a risk category C application.', { selector: '[data-field="rationale"]' })).toBeTruthy()
    expect(within(within(group).getByRole('table', { name: 'Facts' })).getAllByRole('row').map((row) => row.textContent))
      .toEqual(['envproductionpath', 'app.riskCategoryCstatic'])
    expect(within(group).getByRole('list', { name: 'Fact notes' }).textContent).toBe('facts source catalog failed: timeout')
  })

  it('renders no approval block for executions without a rationale or facts', () => {
    renderFor(approvalDef,
      execution({ nodeId: approvalDef.id, kind: 'Code', summary: 'No rule needs a human' }),
      execution({ id: 'empty', nodeId: approvalDef.id, kind: 'Code', iteration: 2, summary: 'x', approval: { rationale: null, facts: [], factNotes: null } }),
    )

    expect(screen.queryAllByRole('group', { name: 'Approval rationale' })).toHaveLength(0)
  })

  it('shows the verdict, including a false required and a not-checked list', () => {
    const reason = 'the PR is large (size L, LargeSizes)'
    const { container, unmount } = renderFor(approvalDef, execution({
      nodeId: approvalDef.id,
      kind: 'Code',
      summary: null,
      approval: noHumanApproval,
    }))

    expect(container.querySelector('[data-field="human-required"]')?.textContent).toBe('No human required')
    expect(screen.getByText(reason)).toBeTruthy()
    expect(screen.getByText('ci-green')).toBeTruthy()
    unmount()

    const required = renderFor(approvalDef, execution({
      nodeId: approvalDef.id,
      kind: 'Code',
      summary: null,
      approval: humanRequiredApproval,
    }))
    expect(required.container.querySelector('[data-field="human-required"]')?.textContent).toBe('Human required')
    expect(required.container.querySelector('[data-field="rationale"]')).toBeNull()
    required.unmount()

    const unchecked = renderFor(approvalDef, execution({
      nodeId: approvalDef.id,
      kind: 'Code',
      summary: null,
      approval: botApproval,
    }))
    expect(unchecked.container.textContent).toContain('ci-green')
    expect(unchecked.container.querySelector('[data-field="human-required"]')).toBeNull()
  })
})

describe('NodeSidePanel gate reasons (GitHub #227)', () => {
  const gateDef: WorkflowNodeDto = { id: 'human-approve', kind: 'Gate', run: null, description: 'A person approves.', params: {} }
  const reasonDetails = [
    {
      kind: 'check-requires-human' as const,
      text: 'check SOME_CHECK requires a human',
      checkId: 'SOME_CHECK',
      title: 'The change adds, removes or rewires resources and needs a person',
      severity: 'Major',
    },
    { kind: 'text' as const, text: 'size L is in LargeSizes' },
  ]

  it('lists each reason with the check id as a check link and its title next to it, with the text output one click away', () => {
    renderFor(gateDef, execution({
      nodeId: gateDef.id,
      kind: 'Gate',
      status: 'Waiting',
      outcome: null,
      summary: 'Waiting on a human decision (@org/team-a): check SOME_CHECK requires a human; size L is in LargeSizes',
      reasonDetails,
    }))

    const reasons = screen.getByTestId('execution-reasons')
    expect(within(reasons).getByText('Waiting on a human decision (@org/team-a)')).toBeTruthy()
    const link = within(reasons).getByTestId('check-link-SOME_CHECK')
    expect(link.textContent).toBe('SOME_CHECK')
    expect(link.getAttribute('href')).toBe('/review-checks/SOME_CHECK')
    expect(within(reasons).getByTestId('check-title-SOME_CHECK').textContent).toBe(' · The change adds, removes or rewires resources and needs a person')
    expect(within(reasons).getByText('size L is in LargeSizes', { exact: false })).toBeTruthy()
    expect(screen.queryByText(/^Waiting on a human decision \(@org\/team-a\): check SOME_CHECK/)).toBeNull()
    expect(screen.getByRole('button', { name: 'Show text output' })).toBeTruthy()
  })

  it('keeps the plain summary when the execution has no structured reasons', () => {
    renderFor(gateDef, execution({ nodeId: gateDef.id, kind: 'Gate', outcome: null, summary: 'Waiting on a human decision: check OLD requires a human' }))

    expect(screen.queryByTestId('execution-reasons')).toBeNull()
    expect(screen.getByText('Waiting on a human decision: check OLD requires a human')).toBeTruthy()
  })
})

describe('NodeSidePanel prompt execution (GH-63)', () => {
  const promptDef: WorkflowNodeDto = {
    id: 'compose',
    kind: 'Prompt',
    run: null,
    description: 'Compose the review summary.',
    params: { inputs: ['verify', 'categorise'], prompt: 'Summarise {{input.verify}}.', outputSchema: { headline: 'string' } },
  }

  it('shows the input blocks, parsed output and call metadata, and a failed-continued fallback, with no raw view', () => {
    renderFor(
      promptDef,
      execution({
        nodeId: 'compose',
        kind: 'Prompt',
        outcome: null,
        summary: null,
        prompt: {
          fields: [{ key: 'headline', value: 'Tighten the cache key' }, { key: 'risk', value: 'low' }],
          attempts: [
            { provider: 'primary', outcome: 'Malformed', model: 'gpt-5.6-luna', inputTokens: 120, outputTokens: 30, costUsd: 0.002, costBasis: 'metered', latencyMs: 900 },
            { provider: 'fallback', outcome: 'Ok', model: 'claude-sonnet-5-5', inputTokens: 140, outputTokens: 40, costUsd: 0.004, costBasis: 'metered', latencyMs: 1500 },
          ],
          failureReason: null,
        },
      }),
      execution({
        id: 'execution-2',
        nodeId: 'compose',
        kind: 'Prompt',
        iteration: 2,
        status: 'FailedContinued',
        outcome: null,
        summary: null,
        prompt: { fields: null, attempts: [], failureReason: "Prompt chain 'fast' failed (Exhausted): primary timeout" },
      }),
    )

    const [answered, continued] = screen.getAllByRole('group', { name: 'Prompt execution' })
    expect(within(within(answered).getByRole('list', { name: 'Input blocks' })).getAllByRole('listitem').map((li) => li.textContent))
      .toEqual(['input.verify', 'input.categorise'])
    expect(within(within(answered).getByRole('table', { name: 'Parsed output' })).getAllByRole('row').map((row) => row.textContent))
      .toEqual(['headlineTighten the cache key', 'risklow'])
    const calls = within(within(answered).getByRole('table', { name: 'Prompt calls' })).getAllByRole('row').map((row) => row.textContent)
    expect(calls.slice(1)).toEqual(['primarygpt-5.6-lunaMalformed120/30$0.00200.9s', 'fallbackclaude-sonnet-5-5Ok140/40$0.00401.5s'])
    expect(within(answered).queryByText(/legacy body used/)).toBeNull()
    expect(within(answered).getByText('No raw prompt or response is stored.')).toBeTruthy()

    expect(within(continued).getByText(/primary timeout/, { selector: '[data-field="failure-reason"]' })).toBeTruthy()
    expect(within(continued).getByText('Continued: legacy body used.')).toBeTruthy()
    expect(within(continued).queryByRole('table', { name: 'Parsed output' })).toBeNull()
    expect(screen.queryByRole('button', { name: /raw/i })).toBeNull()
  })

  it('C2110 lists the context blocks a Prompt opts into after its input blocks', () => {
    renderFor(
      { ...promptDef, params: { ...promptDef.params, context: ['diff', 'findings'], timeout: 45 } },
      execution({
        nodeId: 'compose',
        kind: 'Prompt',
        outcome: null,
        summary: null,
        prompt: { fields: [{ key: 'headline', value: 'Short' }], attempts: [], failureReason: null },
      }),
    )

    const block = screen.getByRole('group', { name: 'Prompt execution' })
    expect(within(within(block).getByRole('list', { name: 'Input blocks' })).getAllByRole('listitem').map((li) => li.textContent))
      .toEqual(['input.verify', 'input.categorise', 'context.diff', 'context.findings'])
  })

  it('renders no prompt block for other kinds or rows without prompt output', () => {
    renderPanel(execution({ prompt: null }), execution({ id: 'legacy', iteration: 2, summary: 'legacy summary' }))

    expect(screen.queryAllByRole('group', { name: 'Prompt execution' })).toHaveLength(0)
    expect(screen.queryByText('No raw prompt or response is stored.')).toBeNull()
  })
})

describe('NodeSidePanel one-shot CLI (GitHub #120)', () => {
  const reviewerDef: WorkflowNodeDto = { id: 'reviewer', kind: 'Agent', run: 'Reviewer', description: 'One reviewer group.', params: {} }

  it('shows the CLI profile and version an execution recorded, and nothing for rows without one', () => {
    renderFor(
      reviewerDef,
      execution({ id: 'cli', nodeId: 'reviewer', kind: 'Agent', itemKey: 'security', model: 'claude-opus-5-5', cliName: 'codex', cliVersion: '0.172.0' }),
      execution({ id: 'plain', nodeId: 'reviewer', kind: 'Agent', iteration: 2, itemKey: 'correctness', model: 'claude-sonnet-5-5' }),
    )

    expect(screen.getByText('cli codex 0.172.0')).toBeTruthy()
    expect(screen.getAllByText(/^cli /)).toHaveLength(1)
  })

  it('shows where each execution cost came from under its cost (GitHub #152), and nothing for rows without a source', () => {
    renderFor(
      reviewerDef,
      execution({ id: 'table', nodeId: 'reviewer', kind: 'Agent', itemKey: 'security', costUsd: 3.15, costSource: 'price-table' }),
      execution({ id: 'codex', nodeId: 'reviewer', kind: 'Agent', iteration: 2, itemKey: 'style', costSource: 'unpriced' }),
      execution({ id: 'own', nodeId: 'reviewer', kind: 'Agent', iteration: 3, itemKey: 'docs', costUsd: 0.4, costSource: 'cli' }),
      execution({ id: 'plain', nodeId: 'reviewer', kind: 'Agent', iteration: 4, itemKey: 'correctness' }),
    )

    expect(screen.getByTestId('cost-source-table').textContent).toBe('price table')
    expect(screen.getByTestId('cost-source-codex').textContent).toBe('unpriced')
    expect(screen.getByTestId('cost-source-own').textContent).toBe('CLI figure')
    expect(screen.queryByTestId('cost-source-plain')).toBeNull()
  })

  it('names the table that priced each execution beside its source (GitHub #152 follow-up)', () => {
    renderFor(
      reviewerDef,
      execution({ id: 'gw', nodeId: 'reviewer', kind: 'Agent', itemKey: 'security', costUsd: 3.4, costSource: 'price-table', costTable: 'gateway 2026-12' }),
      execution({ id: 'cc', nodeId: 'reviewer', kind: 'Agent', iteration: 2, itemKey: 'docs', costUsd: 5.1, costSource: 'cli', costTable: 'claude-code 2.1.261' }),
    )

    expect(screen.getByTestId('cost-source-gw').textContent).toBe('price table · gateway 2026-12')
    expect(screen.getByTestId('cost-source-cc').textContent).toBe('CLI figure · claude-code 2.1.261')
    expect(screen.getByTestId('cost-source-cc').getAttribute('title')).toContain('Priced by: claude-code 2.1.261')
  })

  it('names the credential profile that paid for an execution (GitHub #157), and nothing on Default', () => {
    renderFor(
      reviewerDef,
      execution({ id: 'ab', nodeId: 'reviewer', kind: 'Agent', itemKey: 'security', costUsd: 1.2, credentialProfile: 'ab-tests' }),
      execution({ id: 'default', nodeId: 'reviewer', kind: 'Agent', iteration: 2, itemKey: 'style', costUsd: 0.3 }),
    )

    expect(screen.getByTestId('credential-profile-ab').textContent).toBe('key ab-tests')
    expect(screen.queryByTestId('credential-profile-default')).toBeNull()
  })

  it('shows the fingerprints of the keys an execution used (GitHub #158), and nothing when none was recorded', () => {
    renderFor(
      reviewerDef,
      execution({ id: 'fp', nodeId: 'reviewer', kind: 'Agent', itemKey: 'security', credentialFingerprint: '...0001 sha256:1a2b3c4d' }),
      execution({ id: 'none', nodeId: 'reviewer', kind: 'Agent', iteration: 2, itemKey: 'style' }),
    )

    expect(screen.getByTestId('credential-fingerprint-fp').textContent).toBe('...0001 sha256:1a2b3c4d')
    expect(screen.queryByTestId('credential-fingerprint-none')).toBeNull()
  })

  it('shows the prompt cache read, write and uncached input under the tokens (GitHub #162), and nothing when not recorded', () => {
    renderFor(
      reviewerDef,
      execution({
        id: 'warm', nodeId: 'reviewer', kind: 'Agent', itemKey: 'security', inputTokens: 90_000, outputTokens: 2_000,
        promptCacheReadTokens: 84_000, promptCacheWriteTokens: 5_000, uncachedInputTokens: 1_000,
      }),
      execution({ id: 'older', nodeId: 'reviewer', kind: 'Agent', iteration: 2, itemKey: 'style', inputTokens: 900, outputTokens: 20 }),
    )

    expect(screen.getByTestId('prompt-cache-warm').textContent).toBe('cache 84.0k read · 5.0k write · 1.0k uncached')
    expect(screen.queryByTestId('prompt-cache-older')).toBeNull()
  })

  it('shows the cap and the call totals of a capped reviewer (GitHub #164), and nothing for one that finished', () => {
    renderFor(
      reviewerDef,
      execution({
        id: 'capped', nodeId: 'reviewer', kind: 'Agent', itemKey: 'security', outcome: 'capped', inputTokens: 2_100_000, outputTokens: 9_000,
        cap: { limit: 'MaxTurns', reason: 'MaxTurns 100 reached', turns: 101, inputTokens: 2_100_000, costUsd: 1.2, minutes: 8.8 },
      }),
      execution({ id: 'done', nodeId: 'reviewer', kind: 'Agent', iteration: 2, itemKey: 'style', inputTokens: 900, outputTokens: 20 }),
    )

    const cap = screen.getByTestId('cap-capped').textContent
    expect(cap).toContain('capped: MaxTurns 100 reached')
    expect(cap).toContain('101 turns · 2.10M in · $1.20 · 8.8 min')
    expect(screen.queryByTestId('cap-done')).toBeNull()
  })

  it("shows a reviewer call's turns and tool calls by tool (GitHub #201), and nothing when it counted none", () => {
    renderFor(
      reviewerDef,
      execution({
        id: 'counted', nodeId: 'reviewer', kind: 'Agent', itemKey: 'correctness', inputTokens: 90_000, outputTokens: 2_000,
        activity: { turns: 27, toolCalls: 38, tools: { Grep: 14, Read: 22, Glob: 2 } },
      }),
      execution({ id: 'seat', nodeId: 'reviewer', kind: 'Agent', iteration: 2, itemKey: 'style', inputTokens: 900, outputTokens: 20 }),
    )

    expect(screen.getByTestId('activity-counted').textContent).toBe('27 turns · 38 tool calls (Read 22, Grep 14, Glob 2)')
    expect(screen.queryByTestId('activity-seat')).toBeNull()
  })
})

describe('NodeSidePanel model-call cache (GitHub #118)', () => {
  const reviewerDef: WorkflowNodeDto = { id: 'reviewer', kind: 'Agent', run: 'Reviewer', description: 'One reviewer group.', params: {} }
  const key = '1a2b3c4d5e6f'.padEnd(64, '0')

  it('shows a hit with its key prefix and what it saved, a miss and a bypass, and nothing when the cache was not in play', () => {
    renderFor(
      reviewerDef,
      execution({ id: 'hit', nodeId: 'reviewer', kind: 'Agent', itemKey: 'security', cacheStatus: 'hit', cacheKey: key, cacheSavedUsd: 0.0234 }),
      execution({ id: 'miss', nodeId: 'reviewer', kind: 'Agent', iteration: 2, itemKey: 'security', cacheStatus: 'miss', cacheKey: key }),
      execution({ id: 'bypassed', nodeId: 'reviewer', kind: 'Agent', iteration: 3, itemKey: 'security', cacheStatus: 'bypassed' }),
      execution({ id: 'plain', nodeId: 'reviewer', kind: 'Agent', iteration: 4, itemKey: 'correctness' }),
    )

    expect(screen.getByText('cache hit 1a2b3c4d5e6f saved $0.0234').getAttribute('title')).toContain(key)
    expect(screen.getByText('cache miss 1a2b3c4d5e6f')).toBeTruthy()
    expect(screen.getByText('cache bypassed')).toBeTruthy()
    expect(screen.getAllByText(/^cache /)).toHaveLength(3)
  })
})

describe('NodeSidePanel model-call cache reason (GitHub #136)', () => {
  function renderWithRun(...execs: NodeExecutionDto[]) {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    return render(
      <QueryClientProvider client={client}>
        <MantineProvider forceColorScheme="dark">
          <NodeSidePanel def={def} runId="run-1" execs={execs} iteration={1} now={0} policyPending={false} policyUnavailable={false} />
        </MantineProvider>
      </QueryClientProvider>,
    )
  }

  it('shows the kept one-line reason with a details link to the cache route, and nothing without a reason', () => {
    const reason = 'miss: cli.version 2.1.327 → 2.1.330; pack.suffix changed; everything else equal'
    renderWithRun(
      execution({ id: 'missed', cacheStatus: 'miss', cacheKey: 'a'.repeat(64), cacheReason: reason }),
      execution({ id: 'quiet', iteration: 2, cacheStatus: 'miss', cacheKey: 'b'.repeat(64) }),
      execution({ id: 'plain', iteration: 3 }),
    )

    const line = screen.getByTestId('cache-reason-missed')
    expect(line.textContent).toBe(reason)
    expect(line.getAttribute('title')).toBe(reason)
    const link = screen.getByRole('link', { name: 'Model-call cache details for categorise iteration 1' })
    expect(link.getAttribute('href')).toBe('/api/review-runs/run-1/nodes/missed/cache')
    expect(link.getAttribute('target')).toBe('_blank')
    expect(screen.queryByTestId('cache-reason-quiet')).toBeNull()
    expect(screen.queryByTestId('cache-reason-plain')).toBeNull()
    expect(screen.getAllByRole('link', { name: /^Model-call cache details/ })).toHaveLength(1)
  })

  it('shows the reason without a link when the run is not known', () => {
    renderFor(def, execution({ id: 'hit', cacheStatus: 'hit', cacheKey: 'c'.repeat(64), cacheReason: 'hit: served from an entry cached 2026-12-03 10:15 UTC' }))

    expect(screen.getByTestId('cache-reason-hit').textContent).toBe('hit: served from an entry cached 2026-12-03 10:15 UTC')
    expect(screen.queryByRole('link', { name: /^Model-call cache details/ })).toBeNull()
  })
})

describe('NodeSidePanel context plan (GitHub #172)', () => {
  const planDef: WorkflowNodeDto = { id: 'context-plan', kind: 'Decision', run: 'ContextPlan', description: 'Plans the pack context.', params: {} }

  it('lists every file of the plan ledger with its decision, reason, tokens and the rule that chose it', () => {
    renderFor(
      planDef,
      execution({
        id: 'plan', nodeId: 'context-plan', outcome: null, summary: 'Context plan (rules): 1 full, 0 snippet, 1 summary, 0 skip',
        contextPlan: {
          mode: 'rules', budgetTokens: 40_000, sharedTokens: 1_200,
          planLedger: [
            { path: 'src/Billing/Tax.cs', class: 'Production', role: 'changed', decision: 'Full', reason: 'production file, changed in this scope', tokens: 1_200, by: 'rule:changed-production' },
            { path: 'Approvals/A.verified.txt', class: 'Snapshot', role: 'changed', decision: 'Summary', reason: 'snapshot/fixture file, changed (+1 -0); summarised', tokens: 24, by: 'rule:summarised-class' },
          ],
        },
      }),
    )

    const group = screen.getByRole('group', { name: 'Context plan' })
    expect(within(group).getByText('rules: 1 full · 0 snippet · 1 summary · 0 skip · shared 1.2k of 40.0k tokens')).toBeTruthy()
    const rows = within(screen.getByRole('table', { name: 'Plan ledger' })).getAllByRole('row').slice(1)
    expect(rows.map((r) => r.getAttribute('data-decision'))).toEqual(['Full', 'Summary'])
    expect(rows[0].textContent).toContain('src/Billing/Tax.cs (production, changed): production file, changed in this scope')
    expect(rows[0].textContent).toContain('rule:changed-production')
    expect(rows[1].textContent).toContain('rule:summarised-class')
    expect(within(group).queryByText(/Expected extra per run/)).toBeNull()
  })

  it('shows the expected extra tokens per run and a budget the reviewer groups lowered (GitHub #172 follow-up)', () => {
    renderFor(
      planDef,
      execution({
        id: 'plan', nodeId: 'context-plan', outcome: null, summary: 'Context plan (rules)',
        contextPlan: {
          mode: 'rules', budgetTokens: 20_000, sharedTokens: 19_800, planLedger: [],
          budget: { sharedTokenBudget: 40_000, runTokenBudget: 80_000, groups: 4, prefixHitRate: null, prefixHitSamples: 0, expectedWrites: 4, tokens: 20_000 },
        },
      }),
    )

    const group = screen.getByRole('group', { name: 'Context plan' })
    expect(within(group).getByText(
      'Expected extra per run: +19.8k tokens × 4 groups = 79.2k if each group writes it to the prompt cache · budget 20.0k = RunTokenBudget 80.0k / 4 expected cache writes',
    )).toBeTruthy()
  })
})

describe('NodeSidePanel download (2026-12-17)', () => {
  function renderDownload(node: WorkflowNodeDto, ...execs: NodeExecutionDto[]) {
    return renderWithProviders(
      <NodeSidePanel def={node} runId="run-1" execs={execs} iteration={1} now={0} policyPending={false} policyUnavailable={false} />)
  }
  const reviewer: WorkflowNodeDto = { id: 'reviewer', kind: 'Agent', run: 'Reviewer', description: 'One reviewer group.', params: {} }

  it('takes the one agent the panel shows by step and item, and offers each execution on its own', async () => {
    const user = userEvent.setup()
    renderDownload(reviewer,
      execution({ id: 'sec-1', nodeId: 'reviewer', kind: 'Agent', itemKey: 'security' }),
      execution({ id: 'sec-2', nodeId: 'reviewer', kind: 'Agent', itemKey: 'security', iteration: 2 }))

    await user.click(screen.getByRole('button', { name: 'Download reviewer · security (2 executions)' }))
    expect(await screen.findByRole('link', { name: 'Download zip' }))
      .toHaveAttribute('href', '/api/review-runs/run-1/artifacts.zip?node=reviewer&item=security')
    await user.keyboard('{Escape}')

    await user.click(screen.getByTestId('review-execution-download-sec-2'))
    expect(await screen.findByRole('link', { name: 'Download zip' }))
      .toHaveAttribute('href', '/api/review-runs/run-1/artifacts.zip?execution=sec-2')
  })

  it('takes the whole fan-out group when the panel shows several agents, and offers nothing before the step ran', async () => {
    const user = userEvent.setup()
    const { unmount } = renderDownload(reviewer,
      execution({ id: 'a', nodeId: 'reviewer', kind: 'Agent', itemKey: 'security' }),
      execution({ id: 'b', nodeId: 'reviewer', kind: 'Agent', itemKey: 'style' }))

    await user.click(screen.getByRole('button', { name: 'Download reviewer (2 executions)' }))
    expect(await screen.findByRole('link', { name: 'Download zip' })).toHaveAttribute('href', '/api/review-runs/run-1/artifacts.zip?node=reviewer')
    unmount()

    renderDownload(reviewer)
    expect(screen.queryByTestId('review-node-download')).not.toBeInTheDocument()
  })
})
