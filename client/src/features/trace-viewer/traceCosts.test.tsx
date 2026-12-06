import { describe, expect, it } from 'vitest'
import { renderWithProviders, screen, within } from '../../test/utils'
import { cacheHitLabel, formatSpanTokens, hidesZeroUsage, spanCostLabel } from './traceFormat'
import { otlpDocument, type FixtureSpan } from './traceFixtures'
import { buildTranscriptTrace } from './traceModel'
import { TraceViewer } from './TraceViewer'

/** A run trace as the server exports it after GitHub #166: the rolled-up root, a reviewer's turns and a cache hit. */
function runSpans(): FixtureSpan[] {
  return [
    {
      id: 'run',
      name: 'review octo/repo',
      start: 0,
      end: 9000,
      attrs: {
        'openinference.span.kind': 'CHAIN',
        'antiphon.cost_usd': 1.856,
        'antiphon.usage.input_tokens': 930_000,
        'antiphon.usage.output_tokens': 63_100,
        'antiphon.models': ['claude-sonnet', 'gpt-5', 'claude-opus'],
      },
    },
    {
      id: 'reviewer',
      parent: 'run',
      name: 'invoke_agent style',
      start: 100,
      end: 8000,
      attrs: { 'gen_ai.operation.name': 'invoke_agent', 'gen_ai.request.model': 'claude-sonnet', 'antiphon.cost_usd': 0.824 },
    },
    {
      id: 'turn-1',
      parent: 'reviewer',
      name: 'chat claude-sonnet',
      kind: 3,
      start: 200,
      end: 1000,
      attrs: {
        'gen_ai.operation.name': 'chat',
        'gen_ai.usage.input_tokens': 2,
        'gen_ai.usage.output_tokens': 8,
        'gen_ai.usage.cache_read.input_tokens': 2424,
        'gen_ai.usage.cache_creation.input_tokens': 10874,
        'antiphon.turn.cost_usd': 0.0693845,
        'antiphon.turn.cost_source': 'price-table',
        'antiphon.turn.price': 'claude-cli:claude-sonnet',
      },
    },
    {
      id: 'turn-2',
      parent: 'reviewer',
      name: 'chat claude-haiku',
      kind: 3,
      start: 1100,
      end: 2000,
      attrs: {
        'gen_ai.operation.name': 'chat',
        'gen_ai.usage.input_tokens': 40,
        'gen_ai.usage.output_tokens': 4,
        'antiphon.turn.cost_source': 'unpriced',
      },
    },
    {
      id: 'select',
      parent: 'run',
      name: 'chat gpt-5',
      kind: 3,
      start: 8100,
      end: 8101,
      attrs: {
        'gen_ai.operation.name': 'chat',
        'gen_ai.usage.input_tokens': 0,
        'gen_ai.usage.output_tokens': 0,
        'gen_ai.usage.cost': 0,
        'antiphon.cache.status': 'hit',
        'antiphon.cache.saved_usd': 0.21,
        'antiphon.cache.origin.run_id': '1a2b3c4d-0000-4000-8000-000000000001',
      },
    },
  ]
}

describe('trace costs (GitHub #166)', () => {
  const trace = () => buildTranscriptTrace(otlpDocument(runSpans()))

  it('shows a chat row input as uncached + cache read + cache write', () => {
    const built = trace()
    expect(formatSpanTokens(built.spans[2])).toBe('2 + 2.4k read + 10.9k write in / 8 out')
    expect(formatSpanTokens(built.spans[3])).toBe('40 in / 4 out')
  })

  it("estimates a turn's cost from the price table, says 'no price' without a row, and ranks the costliest turns", () => {
    const built = trace()
    const [, , priced, unpriced] = built.spans
    expect(spanCostLabel(priced.metadata)).toEqual({
      text: '~$0.069',
      title: 'estimated from the price table (claude-cli:claude-sonnet): $0.0693845',
    })
    expect(spanCostLabel(unpriced.metadata)?.text).toBe('no price')
    expect(priced.metadata.costRank).toBe(1)
    expect(unpriced.metadata.costRank).toBeNull()
  })

  it('labels a cache hit with its saving and the run it came from instead of zeros', () => {
    const hit = trace().spans[4]
    expect(cacheHitLabel(hit.metadata)).toBe('cache hit · saved $0.210 · from run 1a2b3c4d')
    expect(hidesZeroUsage(hit.metadata)).toBe(true)
    expect(cacheHitLabel(trace().spans[2].metadata)).toBeNull()
  })

  it("names the run's costliest model with the rest counted, from the root's model list", () => {
    const { summary } = trace()
    expect(summary.model).toBe('claude-sonnet')
    expect(summary.models).toEqual(['claude-sonnet', 'gpt-5', 'claude-opus'])
    expect(summary.costUsd).toBe(1.856)
  })

  it('draws the cache-hit label, the cache parts, the estimate and the cost rank on the tree rows', () => {
    renderWithProviders(<TraceViewer document={otlpDocument(runSpans())} loading={false} content={false} onContentChange={() => {}} />)

    expect(screen.getByTestId('trace-summary-model')).toHaveTextContent('claude-sonnet +2')
    expect(screen.getByTestId('trace-summary')).toHaveTextContent('$1.86')

    const hit = screen.getByRole('treeitem', { name: 'chat gpt-5' })
    expect(within(hit).getByTestId('span-cache-hit')).toHaveTextContent('cache hit · saved $0.210 · from run 1a2b3c4d')
    expect(within(hit).queryByTestId('span-tokens')).not.toBeInTheDocument()
    expect(within(hit).queryByTestId('span-cost')).not.toBeInTheDocument()

    const turn = screen.getByRole('treeitem', { name: 'chat claude-sonnet' })
    expect(within(turn).getByTestId('span-tokens')).toHaveTextContent('2 + 2.4k read + 10.9k write in / 8 out')
    expect(within(turn).getByTestId('span-cost')).toHaveTextContent('~$0.069')
    expect(within(turn).getByTestId('span-cost-rank')).toHaveTextContent('#1 cost')
    expect(within(screen.getByRole('treeitem', { name: 'chat claude-haiku' })).getByTestId('span-cost')).toHaveTextContent('no price')
  })
})
