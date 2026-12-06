import { expect, test } from 'vitest'
import { renderWithProviders, screen } from '../../../../test/utils'
import { PlacementScores } from './VerificationDetails'

test('GH155_finding_shows_both_scores_and_marks_the_one_that_placed_it', () => {
  renderWithProviders(
    <PlacementScores finding={{ confidence: 0.4, verifierFacts: 0.86, verification: null, placedBy: 'facts', placement: 'inline' }} />,
  )
  expect(screen.getByTestId('review-finding-scores')).toHaveTextContent('p 0.40 · facts 0.86* · inline')
})

test('GH155_reviewer_placed_finding_marks_the_reviewer_score', () => {
  renderWithProviders(
    <PlacementScores
      finding={{ confidence: 0.7, verifierFacts: null, verification: { facts: 0.5, worth: 0.9, factsReason: null, worthReason: null }, placedBy: 'reviewer', placement: 'below-bar' }}
    />,
  )
  expect(screen.getByTestId('review-finding-scores')).toHaveTextContent('p 0.70* · facts 0.50 · below-bar')
})

test('GH155_finding_placed_before_recording_shows_only_the_reviewer_confidence', () => {
  renderWithProviders(<PlacementScores finding={{ confidence: 0.55, verifierFacts: null, verification: null, placedBy: null, placement: null }} />)
  expect(screen.getByTestId('review-finding-scores')).toHaveTextContent(/^p 0\.55$/)
})
