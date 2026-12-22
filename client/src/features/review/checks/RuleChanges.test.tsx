import { expect, test, vi } from 'vitest'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { NOW } from '../run/runStorySeed'
import { RuleChanges } from './RuleChanges'
import { RULE_CHANGES } from './ruleChangeSeed'

test('the most dismissed check comes first, and its change can be edited, sent or dismissed', async () => {
  const user = userEvent.setup()
  const act = vi.fn()
  renderWithProviders(<RuleChanges items={RULE_CHANGES} now={NOW} onAct={act} />)
  const detail = screen.getByTestId('rule-change-detail')
  expect(detail).toHaveTextContent('9 of 14 dismissed')
  expect(detail).toHaveTextContent('payments-api#588')
  await user.click(within(detail).getByRole('button', { name: 'Edit' }))
  await user.type(within(detail).getByLabelText('The change'), '!')
  await user.click(within(detail).getByRole('button', { name: 'Save the change' }))
  await user.click(within(detail).getByRole('button', { name: 'Open a pull request' }))
  await user.click(within(detail).getByRole('button', { name: 'Dismiss' }))
  expect(act.mock.calls.map((c) => c[1])).toEqual(['edit', 'pull-request', 'dismiss'])
  expect(act.mock.calls[0][2]).toMatch(/!$/)
})

test('one in a pull request links to it and has no buttons', async () => {
  renderWithProviders(<RuleChanges items={RULE_CHANGES} now={NOW} onAct={vi.fn()} />)
  await userEvent.click(screen.getByTestId('rule-change-rc-4'))
  const detail = screen.getByTestId('rule-change-detail')
  expect(within(detail).getByRole('link', { name: /review-layers#47/ })).toBeInTheDocument()
  expect(within(detail).queryByRole('button', { name: 'Dismiss' })).not.toBeInTheDocument()
})
