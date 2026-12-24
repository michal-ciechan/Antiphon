import { expect, test } from 'vitest'
import { SuggestionContext } from '../../../../shared/suggestions'
import { renderWithProviders, screen } from '../../../../test/utils'
import { NOW, ago, seededFinding } from '../runStorySeed'
import { FixProgressLine, FixProgressMark } from './FixProgress'

const asked = seededFinding(612, 'F3', { fixRequest: { by: 'Alice Smith', from: 'agentbot[bot]', at: ago(40) } })
const both = (finding = asked) => <><FixProgressLine finding={finding} now={NOW} /><FixProgressMark finding={finding} /></>

test('GH383_a_requested_fix_names_who_was_asked', () => {
  renderWithProviders(<SuggestionContext.Provider value="all">{both()}</SuggestionContext.Provider>)
  expect(screen.getByTestId('finding-F3-progress')).toHaveTextContent('Fix requested from @agentbot by Alice Smith, 40m ago. Not in a push yet.')
  expect(screen.getByTestId('review-finding-F3-progress')).toHaveTextContent('asked @agentbot')
})

test('GH383_nothing_shows_before_the_suggestion_is_approved_or_without_a_request', () => {
  const { unmount } = renderWithProviders(both())
  expect(screen.queryByTestId('finding-F3-progress')).toBeNull()
  unmount()
  renderWithProviders(<SuggestionContext.Provider value="all">{both(seededFinding(612, 'F3'))}</SuggestionContext.Provider>)
  expect(screen.queryByTestId('finding-F3-progress')).toBeNull()
  expect(screen.queryByTestId('review-finding-F3-progress')).toBeNull()
})

test('GH384_a_partly_fixed_finding_says_what_is_left', () => {
  const partly = seededFinding(612, 'F3', { partlyFixed: true, remaining: 'The typed model was not added.' })
  renderWithProviders(<SuggestionContext.Provider value="all">{both(partly)}</SuggestionContext.Provider>)
  expect(screen.getByTestId('finding-F3-partly')).toHaveTextContent('Partly fixed. Left open: The typed model was not added.')
  expect(screen.getByTestId('review-finding-F3-progress')).toHaveTextContent('partly fixed')
})
