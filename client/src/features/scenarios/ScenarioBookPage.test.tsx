import { describe, expect, it } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { server } from '../../test/mocks/server'
import { renderWithProviders } from '../../test/utils'
import type { ScenarioBookDto, ScenarioShotDto, ScreensRunDto } from '../../api/screens'
import { ScenarioBookPage } from './ScenarioBookPage'

const RUN: ScreensRunDto = {
  id: 'b1', repo: 'acme/widgets', prNumber: 0, headSha: '4f7c2a91d0e5b3c8', baseSha: '', status: 'done', reason: '2 scenario steps at 4f7c2a91d0e5',
  note: '2 steps, 4 screenshots: simple 4.5, obvious 4.0 on average; 1 layout problem.', noteBy: 'rules', stories: 3, changed: 0, flagged: 0,
  storybookUrl: '/api/screens/runs/b1/files/storybook-head/index.html', createdAt: '2026-12-13T09:00:00Z', startedAt: '2026-12-13T09:00:05Z',
  finishedAt: '2026-12-13T09:06:00Z', log: null,
}

function shot(overrides: Partial<ScenarioShotDto> = {}): ScenarioShotDto {
  return {
    id: 's1', viewport: 'desktop', width: 1440, height: 900, url: '/api/screens/runs/b1/files/shots/a.png',
    score: { simple: 5, obvious: 4, why: 'The answer button is the most prominent control.', by: 'agent', baseSimple: null, baseObvious: null },
    override: null, findings: [], storyUrl: null, ...overrides,
  }
}

const BOOK: ScenarioBookDto = {
  repo: 'acme/widgets',
  repos: ['acme/widgets'],
  run: RUN,
  pending: null,
  jobs: [
    {
      job: 'J1', title: 'What needs me now?',
      steps: [
        {
          storyId: 'scenarios-j1--open-home', title: 'Scenarios/J1 What needs me now?', name: '1 Open the home page',
          scenario: { job: 'J1', jobTitle: 'What needs me now?', step: 1, stepTitle: 'Open the home page', person: 'Alice Smith (author)', goal: 'See everything waiting on me' },
          shots: [
            shot(),
            shot({
              id: 's2', viewport: 'phone', width: 390, height: 844,
              score: { simple: 3, obvious: 2, why: 'rules: 30 controls above the fold, 1 heading, 4 actions, 1 layout problem', by: 'rules', baseSimple: null, baseObvious: null },
              findings: [{ kind: 'squeezed', element: 'text "Rename the settlement job?"', other: '4 lines in 60px', introduced: false, rect: null }],
              override: { simple: 4, obvious: null, note: 'Fine on my phone', by: 'dana', updatedAt: '2026-12-13T08:00:00Z' },
            }),
          ],
        },
      ],
    },
  ],
}

describe('GitHub #240: the scenario book', () => {
  it("shows each job's steps with who, the goal, both screenshots, the scores with the reason, findings and people's overrides", async () => {
    server.use(http.get('/api/scenarios', () => HttpResponse.json(BOOK)))
    renderWithProviders(<ScenarioBookPage />)
    const job = await screen.findByTestId('scenario-job-J1')
    expect(within(job).getByText('J1 What needs me now?')).toBeInTheDocument()
    const step = within(job).getByTestId('scenario-step-scenarios-j1--open-home')
    expect(within(step).getByText('1. Open the home page')).toBeInTheDocument()
    expect(within(step).getByText('Alice Smith (author): See everything waiting on me')).toBeInTheDocument()
    expect(within(step).getAllByRole('img')).toHaveLength(2)
    expect(within(step).getByText('The answer button is the most prominent control.')).toBeInTheDocument()
    expect(within(step).getByText('Simple 5')).toBeInTheDocument()
    expect(within(step).getByText('Simple 4')).toBeInTheDocument()
    expect(within(step).getByText('Obvious 2')).toBeInTheDocument()
    expect(within(step).getByText('text "Rename the settlement job?" is squeezed to one word per line')).toBeInTheDocument()
    expect(within(step).getByText(/: Fine on my phone/)).toBeInTheDocument()
    expect(within(step).getByRole('link', { name: '@dana' })).toHaveAttribute('href', '/people/dana')
    expect(screen.getByText(/2 scenario steps at 4f7c2a91d0e5/)).toBeInTheDocument()
  })

  it("saves a person's own score for a step", async () => {
    let posted: unknown = null
    server.use(
      http.get('/api/scenarios', () => HttpResponse.json(BOOK)),
      http.post('/api/scenarios/overrides', async ({ request }) => {
        posted = await request.json()
        return HttpResponse.json({ simple: 2, obvious: null, note: 'Too busy', by: 'alice', updatedAt: '2026-12-13T09:10:00Z' })
      }),
    )
    renderWithProviders(<ScenarioBookPage />)
    const step = await screen.findByTestId('scenario-step-scenarios-j1--open-home')
    await userEvent.click(within(step).getByRole('button', { name: 'Score it myself' }))
    await userEvent.click(within(step).getByRole('textbox', { name: 'Simple' }))
    await userEvent.click(await screen.findByRole('option', { name: '2' }))
    await userEvent.type(within(step).getByRole('textbox', { name: 'Why' }), 'Too busy')
    await userEvent.click(within(step).getByRole('button', { name: 'Save' }))
    await waitFor(() =>
      expect(posted).toEqual({ repo: 'acme/widgets', storyId: 'scenarios-j1--open-home', viewport: 'desktop', simple: 2, obvious: null, note: 'Too busy' }))
  })

  it('says how to start one when no repo has a book', async () => {
    server.use(http.get('/api/scenarios', () => HttpResponse.json({ repo: null, repos: [], run: null, jobs: [], pending: null })))
    renderWithProviders(<ScenarioBookPage />)
    expect(await screen.findByText('No scenario book yet')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Make it now' })).not.toBeInTheDocument()
  })

  it('shows the book being made and starts a new one by hand', async () => {
    let started: unknown = null
    server.use(
      http.get('/api/scenarios', () => HttpResponse.json({ ...BOOK, pending: { ...RUN, id: 'b2', status: 'running', headSha: '9a1b3c5d7e9f0a2b' } })),
      http.post('/api/scenarios/run', async ({ request }) => {
        started = await request.json()
        return HttpResponse.json({ ...RUN, id: 'b3', status: 'queued' })
      }),
    )
    renderWithProviders(<ScenarioBookPage />)
    expect(await screen.findByText('A new book is running')).toBeInTheDocument()
    expect(screen.getByText('At 9a1b3c5d7e9f; the book below is the last one made.')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Make it now' }))
    await waitFor(() => expect(started).toEqual({ repo: 'acme/widgets' }))
  })
})
