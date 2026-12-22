import { expect, test, vi } from 'vitest'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { NOW } from '../run/runStorySeed'
import { RuleChanges } from './RuleChanges'
import { DISMISSED_WEEKS, RULE_CHANGES } from './ruleChangeSeed'

test('the most dismissed check comes first, and its change can be edited, approved or dismissed', async () => {
  const user = userEvent.setup()
  const act = vi.fn()
  renderWithProviders(<RuleChanges items={RULE_CHANGES} weeks={DISMISSED_WEEKS} now={NOW} onAct={act} />)
  const detail = screen.getByTestId('rule-change-detail')
  expect(detail).toHaveTextContent('9 of 14 dismissed')
  expect(detail).toHaveTextContent('payments-api#588')
  await user.click(within(detail).getByRole('button', { name: 'Edit' }))
  await user.type(within(detail).getByLabelText('The change'), '!')
  await user.click(within(detail).getByRole('button', { name: 'Save the change' }))
  await user.click(within(detail).getByRole('button', { name: 'Approve and merge' }))
  await user.click(within(detail).getByRole('button', { name: 'Dismiss' }))
  expect(act.mock.calls.map((c) => c[1])).toEqual(['edit', 'approve', 'dismiss'])
  expect(act.mock.calls[0][2]).toMatch(/!$/)
})

test('one that Antiphon is testing links to its pull request and needs no approval', async () => {
  renderWithProviders(<RuleChanges items={RULE_CHANGES} weeks={DISMISSED_WEEKS} now={NOW} onAct={vi.fn()} />)
  await userEvent.click(screen.getByTestId('rule-change-rc-4'))
  const detail = screen.getByTestId('rule-change-detail')
  expect(within(detail).getByRole('link', { name: /review-layers#47/ })).toBeInTheDocument()
  expect(within(detail).queryByRole('button', { name: 'Approve and merge' })).not.toBeInTheDocument()
  expect(within(detail).queryByRole('button', { name: 'Open a pull request now' })).not.toBeInTheDocument()
})

test('merged changes are apart, newest first, and say what happened to the check since', async () => {
  renderWithProviders(<RuleChanges items={RULE_CHANGES} weeks={DISMISSED_WEEKS} now={NOW} onAct={vi.fn()} />)
  expect(screen.queryByTestId('merged-rc-m1')).not.toBeInTheDocument()
  await userEvent.click(screen.getByText('Merged 7'))
  const rows = screen.getAllByTestId(/^merged-/)
  expect(rows.map((r) => r.dataset.testid)[0]).toBe('merged-rc-m1')
  expect(rows[0]).toHaveTextContent('too early')
  expect(screen.getByTestId('merged-rc-m2')).toHaveTextContent('47% → 11%')
  expect(screen.getByText(/4 dismissed less often, 1 about the same, 1 more often, 1 too early/)).toBeInTheDocument()
  expect(screen.queryByRole('button', { name: 'Dismiss' })).not.toBeInTheDocument()
})
