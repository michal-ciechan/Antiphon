import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, expect, test } from 'vitest'
import type { FindingEventDto } from '../../../../api/reviewEngine'
import { renderWithProviders, screen, settleQueries, userEvent, waitFor } from '../../../../test/utils'
import { server } from '../../../../test/mocks/server'
import { SuggestionContext } from '../../../../shared/suggestions'
import { forceReviewApiMode } from '../../reviewApi'
import { ReplyIntentLine } from './ReplyIntentLine'

beforeEach(() => forceReviewApiMode('http'))
afterEach(() => forceReviewApiMode(null))

const event: FindingEventDto = {
  id: 'e1',
  action: 'Reply',
  actorLogin: 'dana',
  actorDisplayName: null,
  reasonCategory: null,
  scope: null,
  text: 'This is not temporary; only add this label when there is a reason, and document the reason.',
  syncState: 'NotApplicable',
  createdAt: '2026-12-07T10:00:00Z',
  intent: {
    outcome: 'WrongDirection',
    standingInstruction: true,
    confidence: 0.86,
    instruction: 'Only add this label when there is a reason, and document the reason.',
    scope: 'Repo',
    scopePath: null,
    classifier: 'model',
  },
}

test('GH190_reply_shows_its_classification_instruction_and_scope', () => {
  renderWithProviders(<ReplyIntentLine runId="r1" findingId="f1" event={event} />)
  expect(screen.getByTestId('review-reply-intent-label')).toHaveTextContent('Read as: Wrong direction · standing instruction · scope: repo')
  expect(screen.getByTestId('review-reply-intent')).toHaveTextContent('(model p 0.86)')
  expect(screen.getByTestId('review-reply-intent')).toHaveTextContent('Instruction: Only add this label when there is a reason')
})

test('GH388_both_readings_show_only_with_the_suggestion_on_and_a_second_reading', () => {
  const first = { outcome: 'fixed', intent: 'Fixed' as const, confidence: 0.6, model: 'cheap-1' }
  const judged: FindingEventDto = {
    ...event,
    intent: {
      ...event.intent!, outcome: 'WillFix', standingInstruction: false, scope: null, instruction: null, option: 'fixed_elsewhere',
      judgement: { bar: 0.8, first, escalated: true, judge: { outcome: 'fixed_elsewhere', intent: 'WillFix', confidence: 0.93, model: 'strong-1' }, decidedBy: 'judge' },
    },
  }
  const line = (e: FindingEventDto, on = true) => (
    <SuggestionContext value={new Set(on ? ['reply-second-reading'] : [])}>
      <ReplyIntentLine runId="r1" findingId="f1" event={e} />
    </SuggestionContext>
  )
  const off = renderWithProviders(line(judged, false))
  expect(screen.queryByTestId('review-reply-second-reading')).toBeNull()
  off.unmount()

  const on = renderWithProviders(line(judged))
  expect(screen.getByTestId('review-reply-intent-label')).toHaveTextContent('Read as: Will fix (fixed elsewhere)')
  expect(screen.getByTestId('review-reply-second-reading')).toHaveTextContent(
    'First read as fixed at 0.60 by cheap-1, under the 0.80 bar. Second reading: fixed elsewhere at 0.93 by strong-1. The second one counts.')
  on.unmount()

  const judgement = judged.intent!.judgement!
  const failed = renderWithProviders(line({ ...judged, intent: { ...judged.intent!, judgement: { ...judgement, judge: null, decidedBy: 'first', reason: 'It timed out.' } } }))
  expect(screen.getByTestId('review-reply-second-reading')).toHaveTextContent('No second reading, so the first one stands. It timed out.')
  failed.unmount()

  renderWithProviders(line({ ...judged, intent: { ...judged.intent!, judgement: { ...judgement, judge: null, escalated: false, decidedBy: 'first' } } }))
  expect(screen.queryByTestId('review-reply-second-reading')).toBeNull()
})

test('GH190_a_correction_posts_the_new_reading_and_shows_the_classifiers', async () => {
  let body: unknown = null
  server.use(
    http.post('/api/review-findings/:id/events/:eventId/intent', async ({ request }) => {
      body = await request.json()
      return HttpResponse.json({})
    }),
  )
  const { queryClient } = renderWithProviders(<ReplyIntentLine runId="r1" findingId="f1" event={event} />)
  await userEvent.click(screen.getByTestId('review-reply-intent-correct'))
  await userEvent.click(screen.getByTestId('review-reply-intent-save'))
  await waitFor(() => expect(body).not.toBeNull())
  await settleQueries(queryClient)
  expect(body).toEqual({
    outcome: 'WrongDirection',
    standingInstruction: true,
    instruction: 'Only add this label when there is a reason, and document the reason.',
    scope: 'Repo',
    scopePath: null,
  })

  const corrected: FindingEventDto = {
    ...event,
    intent: { ...event.intent!, outcome: 'StandingInstruction', confidence: null, classifier: 'user', correctedBy: 'asmith', classified: event.intent },
  }
  renderWithProviders(<ReplyIntentLine runId="r1" findingId="f1" event={corrected} />)
  expect(screen.getByText(/corrected by asmith/)).toBeInTheDocument()
  expect(screen.getByText(/Classifier read: Wrong direction · standing instruction · scope: repo \(model p 0\.86\)/)).toBeInTheDocument()
})

test('GH382_a_claim_nothing_backs_says_so_and_can_be_corrected', async () => {
  const claimed: FindingEventDto = {
    ...event,
    intent: {
      outcome: 'FixClaimed', standingInstruction: false, confidence: 0.82, instruction: null, scope: null, scopePath: null, classifier: 'model',
      pick: 'Fixed', note: 'The reply names no commit; the next fix check decides.',
    },
  }
  renderWithProviders(<ReplyIntentLine runId="r1" findingId="f1" event={claimed} />)
  expect(screen.getByTestId('review-reply-intent-note')).toHaveTextContent('Classifier answered fixed. The reply names no commit; the next fix check decides.')
  expect(screen.getByTestId('review-reply-intent-label')).toHaveTextContent('Read as: Says fixed, not verified')
  await userEvent.click(screen.getByTestId('review-reply-intent-correct'))
  expect(screen.getByRole('textbox', { name: 'Means' })).toHaveValue('Says fixed, not verified')
})
