import { describe, expect, it } from 'vitest'
import type { ReviewGroupPlanDto } from '../../../api/reviewEvals'
import { renderWithProviders, screen, within } from '../../../test/utils'
import { GroupPlanTable } from './ReviewRoutingPage'

function plan(overrides: Partial<ReviewGroupPlanDto> = {}): ReviewGroupPlanDto {
  return {
    grouping: 'split',
    effective: true,
    reviewers: 2,
    estimatedCostUsd: 0.0061,
    pricedCostUsd: 0.0061,
    unpricedGroups: 0,
    groups: [
      {
        key: 'csharp',
        checkIds: ['C1', 'C2'],
        categories: ['csharp'],
        routedFrom: null,
        bypass: false,
        tier: 'standard',
        route: 'tier standard from severity',
        provider: 'claude-cli',
        model: 'sonnet',
        suffixTokens: 26,
        inputTokens: 1026,
        outputTokens: 100,
        estimatedCostUsd: 0.0046,
        priceSource: 'price table claude-cli:sonnet',
      },
      {
        key: 'tests@chain-completions-cheap',
        checkIds: ['T1'],
        categories: ['tests'],
        routedFrom: ['tests'],
        bypass: false,
        tier: 'standard',
        route: 'chain completions-cheap from category, fallback tier deep',
        chainFallback: 'deep',
        provider: 'cheap-http',
        model: 'mini',
        suffixTokens: 13,
        inputTokens: 1013,
        outputTokens: 100,
        estimatedCostUsd: null,
        priceSource: 'no price table for cheap-http',
      },
    ],
    ...overrides,
  }
}

describe('GroupPlanTable (GitHub #153)', () => {
  it('lists each projected reviewer with its routed-from categories, model and estimated cost', () => {
    renderWithProviders(<GroupPlanTable plan={plan({ estimatedCostUsd: null, unpricedGroups: 1 })} />)

    const table = screen.getByTestId('group-plan-split')
    expect(within(table).getByText('current policy')).toBeInTheDocument()
    expect(within(table).getByText(/2 reviewers · estimated unknown \(1 unpriced; priced part \$0\.0061\)/)).toBeInTheDocument()
    expect(within(table).getByText('claude-cli sonnet')).toBeInTheDocument()
    expect(within(table).getByText('$0.0046')).toBeInTheDocument()
    expect(within(table).getByText('tests')).toBeInTheDocument()
    expect(within(table).getByText(/falls back to tier deep/)).toBeInTheDocument()
    expect(within(table).getByText('unknown')).toHaveAttribute('title', 'no price table for cheap-http')
  })

  it('shows the total when every reviewer is priced', () => {
    renderWithProviders(<GroupPlanTable plan={plan({ grouping: 'absorb', effective: false, reviewers: 1 })} />)

    const table = screen.getByTestId('group-plan-absorb')
    expect(within(table).queryByText('current policy')).not.toBeInTheDocument()
    expect(within(table).getByText('1 reviewer · estimated $0.0061')).toBeInTheDocument()
  })
})
