import { describe, expect, it, vi } from 'vitest'
import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { server } from '../../test/mocks/server'
import { renderWithProviders } from '../../test/utils'
import type { ChangeViewDto, FlowStripDto } from '../../api/flows'
import type { ScreenShotDto, ScreensViewDto } from '../../api/screens'
import { ChangeView } from './ChangeViewerPage'
import { ScreensView } from './ScreensPanel'

const strip: FlowStripDto = {
  flow: 'feature', revision: 'abc123def456', layer: 'repo', source: 'rules', reason: 'paths client/**', unsure: false,
  stages: [
    { id: 'ui', label: 'UI review', review: 'ui', state: 'done', advisory: true, detail: 'advisory: 1 of 2 stories changed on screen; never blocks the merge', waitingOn: null },
    { id: 'code', label: 'Code review', review: 'code', state: 'current', advisory: false, detail: null, waitingOn: null },
  ],
  current: 'code', waitingOnPerson: false, problems: [],
}

const RUN = 'a1b2c3d4-0000-0000-0000-000000000001'

function shot(overrides: Partial<ScreenShotDto> = {}): ScreenShotDto {
  return {
    id: 's1', storyId: 'pages-team-home--desktop', title: 'Pages/Team home', name: 'Desktop', file: 'client/src/features/teamHome/TeamHomePage.stories.tsx',
    why: 'imports client/src/features/flows/StageStrip.tsx', viewport: 'desktop', width: 1440, height: 900,
    beforeUrl: `/api/screens/runs/${RUN}/files/shots/home--desktop.before.png`,
    afterUrl: `/api/screens/runs/${RUN}/files/shots/home--desktop.after.png`,
    diffUrl: `/api/screens/runs/${RUN}/files/shots/home--desktop.diff.png`,
    diffRatio: 0.042, changed: true,
    findings: [
      { kind: 'overlap', element: 'button "Save"', other: 'button "Cancel"', introduced: true, rect: { x: 60, y: 12, width: 30, height: 28 } },
      { kind: 'clipped', element: 'tab "Archive"', other: 'div.tabs', introduced: false, rect: null },
    ],
    storyUrl: `/api/screens/runs/${RUN}/files/storybook-head/index.html?path=/story/pages-team-home--desktop`,
    ...overrides,
  }
}

function screensView(overrides: Partial<ScreensViewDto> = {}): ScreensViewDto {
  return {
    repo: 'acme/widgets', prNumber: 7,
    run: {
      id: RUN, repo: 'acme/widgets', prNumber: 7, headSha: 'headsha1234567', baseSha: 'basesha', status: 'done', reason: null,
      note: 'The team home strip moved below the title.\n\nFlagged by the layout check:\n- Pages/Team home / Desktop at desktop: button "Save" overlaps button "Cancel"',
      noteBy: 'agent', stories: 2, changed: 1, flagged: 1, storybookUrl: `/api/screens/runs/${RUN}/files/storybook-head/index.html`,
      createdAt: '2026-12-12T11:00:00Z', startedAt: '2026-12-12T11:00:05Z', finishedAt: '2026-12-12T11:04:00Z', log: null,
    },
    shots: [
      shot(),
      shot({ id: 's2', viewport: 'phone', width: 390, height: 844, diffRatio: 0.031, findings: [] }),
      shot({ id: 's3', storyId: 'components-badge--default', title: 'Components/Badge', name: 'Default', why: 'changed story file', changed: false, diffRatio: 0, findings: [], diffUrl: `/api/screens/runs/${RUN}/files/shots/badge.diff.png` }),
      shot({ id: 's4', storyId: 'components-new--default', title: 'Components/New', name: 'Default', beforeUrl: null, diffUrl: null, findings: [] }),
    ],
    comments: [],
    canSendToAgent: true,
    cannotSendReason: null,
    ...overrides,
  }
}

describe('Screens tab (GitHub #238)', () => {
  it('shows the run, the agent note, and per story before/after with the change badge and findings', () => {
    renderWithProviders(<ScreensView data={screensView()} />)
    expect(screen.getByTestId('screens-status')).toHaveTextContent('done')
    expect(screen.getByTestId('screens-run')).toHaveTextContent('1 of 2 stories changed on screen at head headsha123, 1 flagged control.')
    expect(screen.getByTestId('screens-note')).toHaveTextContent('Visual check (agent)')
    expect(screen.getByTestId('screens-note')).toHaveTextContent('button "Save" overlaps button "Cancel"')
    const story = screen.getByTestId('screens-story-pages-team-home--desktop')
    expect(within(story).getByText('4.2% changed')).toBeInTheDocument()
    expect(within(story).getByText('1 flagged')).toBeInTheDocument()
    expect(within(story).getByAltText('Pages/Team home / Desktop Before (base) at desktop')).toHaveAttribute('src', expect.stringContaining('.before.png'))
    expect(within(story).getByAltText('Pages/Team home / Desktop After (head) at desktop')).toHaveAttribute('src', expect.stringContaining('.after.png'))
    const findings = within(story).getByTestId('screens-findings')
    expect(findings).toHaveTextContent('new overlap')
    expect(findings).toHaveTextContent('button "Save" overlaps button "Cancel"')
    expect(findings).toHaveTextContent('tab "Archive" is clipped by div.tabs')
    // The introduced finding is boxed on the head screenshot.
    expect(within(story).getAllByTestId('screens-finding-box')).toHaveLength(1)
    expect(within(screen.getByTestId('screens-story-components-new--default')).getByText('new')).toBeInTheDocument()
    expect(within(screen.getByTestId('screens-story-components-new--default')).getByText('Not at the base (a new story).')).toBeInTheDocument()
    expect(within(screen.getByTestId('screens-story-components-badge--default')).getByText('unchanged')).toBeInTheDocument()
  })

  it('opens the head story live in Storybook and switches viewport and diff', async () => {
    const user = userEvent.setup()
    renderWithProviders(<ScreensView data={screensView()} />)
    const story = screen.getByTestId('screens-story-pages-team-home--desktop')
    expect(within(story).getByRole('link', { name: /Open in Storybook/ })).toHaveAttribute(
      'href', `/api/screens/runs/${RUN}/files/storybook-head/index.html?path=/story/pages-team-home--desktop`)
    expect(screen.getByRole('link', { name: /Storybook \(head\)/ })).toHaveAttribute('href', `/api/screens/runs/${RUN}/files/storybook-head/index.html`)
    await user.click(within(story).getByText('phone 390'))
    expect(within(story).getByText('3.1% changed')).toBeInTheDocument()
    await user.click(within(story).getByText('Diff'))
    expect(within(story).getByAltText('Pages/Team home / Desktop Diff at phone')).toHaveAttribute('src', expect.stringContaining('.diff.png'))
  })

  it('pins a comment to a dragged rectangle (fractions of the image)', async () => {
    let posted: Record<string, unknown> | null = null
    server.use(
      http.post('/api/screens/comments', async ({ request }) => {
        posted = (await request.json()) as Record<string, unknown>
        return HttpResponse.json({ id: 'c1', ...posted, author: 'admin', state: 'open', sentTo: null, fixId: null, createdAt: '2026-12-12T12:00:00Z' })
      }),
    )
    const user = userEvent.setup()
    renderWithProviders(<ScreensView data={screensView()} />)
    const story = screen.getByTestId('screens-story-pages-team-home--desktop')
    const after = within(story).getByTestId('screens-shot-after')
    vi.spyOn(after, 'getBoundingClientRect').mockReturnValue({ left: 0, top: 0, width: 200, height: 100, right: 200, bottom: 100, x: 0, y: 0, toJSON: () => ({}) })
    fireEvent.pointerDown(after, { clientX: 20, clientY: 10 })
    fireEvent.pointerMove(after, { clientX: 120, clientY: 60 })
    fireEvent.pointerUp(after, { clientX: 120, clientY: 60 })
    expect(within(story).getByTestId('screens-draft-rect')).toBeInTheDocument()
    await user.type(within(story).getByLabelText('Comment on the after screenshot'), 'The buttons overlap here')
    await user.click(within(story).getByRole('button', { name: 'Add comment' }))
    await waitFor(() => expect(posted).not.toBeNull())
    expect(posted).toMatchObject({
      repo: 'acme/widgets', prNumber: 7, runId: RUN, storyId: 'pages-team-home--desktop', viewport: 'desktop', side: 'after',
      rect: { x: 0.1, y: 0.1, width: 0.5, height: 0.5 }, body: 'The buttons overlap here',
    })
  })

  it('sends open comments to the agent or the author, and says when the agent cannot take them', async () => {
    let sent: Record<string, unknown> | null = null
    server.use(
      http.post('/api/screens/send', async ({ request }) => {
        sent = (await request.json()) as Record<string, unknown>
        return HttpResponse.json({ to: 'agent', comments: 1, fixId: 'f1', taskId: 't1', commentUrl: null, message: 'Sent 1 comment(s) to the agent. Its push starts a new screens run.' })
      }),
    )
    const comment = {
      id: 'c1', runId: RUN, storyId: 'pages-team-home--desktop', viewport: 'desktop', side: 'after' as const, rect: { x: 0.1, y: 0.1, width: 0.5, height: 0.5 },
      body: 'The buttons overlap here', author: 'admin', state: 'open' as const, sentTo: null, fixId: null, createdAt: '2026-12-12T12:00:00Z',
    }
    const user = userEvent.setup()
    const { unmount } = renderWithProviders(<ScreensView data={screensView({ comments: [comment] })} />)
    expect(screen.getByTestId('screens-comments')).toHaveTextContent('1 open comment')
    expect(screen.getByTestId('screens-comment')).toHaveTextContent('(after): The buttons overlap here')
    expect(within(screen.getByTestId('screens-comment')).getByRole('link', { name: '@admin' })).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /Send to agent/ }))
    await waitFor(() => expect(screen.getByTestId('screens-sent')).toHaveTextContent('Its push starts a new screens run.'))
    expect(sent).toMatchObject({ repo: 'acme/widgets', prNumber: 7, to: 'agent' })
    unmount()
    renderWithProviders(<ScreensView data={screensView({ comments: [comment], canSendToAgent: false, cannotSendReason: 'The pull request is closed.' })} />)
    expect(screen.getByRole('button', { name: /Send to agent/ })).toBeDisabled()
    expect(screen.getByText('The pull request is closed.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Send to author/ })).toBeEnabled()
  })

  it('shows a failed run with its log and starts it again', async () => {
    let started: Record<string, unknown> | null = null
    server.use(
      http.post('/api/screens/run', async ({ request }) => {
        started = (await request.json()) as Record<string, unknown>
        return HttpResponse.json({})
      }),
    )
    const user = userEvent.setup()
    const base = screensView()
    renderWithProviders(
      <ScreensView data={{ ...base, shots: [], run: { ...base.run!, status: 'failed', reason: 'storybook build exited 1', note: null, log: 'Error: cannot resolve ./Missing' } }} />,
    )
    expect(screen.getByTestId('screens-run')).toHaveTextContent('Failed at head headsha123: storybook build exited 1')
    expect(screen.getByText('Error: cannot resolve ./Missing')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /Run again/ }))
    await waitFor(() => expect(started).toEqual({ repo: 'acme/widgets', prNumber: 7 }))
  })

  it('puts Screens in a tab of a PR change page, opened by &tab=screens', async () => {
    server.use(http.get('/api/screens', () => HttpResponse.json(screensView())))
    const change: ChangeViewDto = {
      title: 'Move the strip', repo: 'acme/widgets', prNumber: 7, url: null, cardId: null, cardIdentifier: null, runId: 'r7', taskId: null,
      ownerLogin: 'bob', strip, flow: null, architecture: [], architectureGate: null, planPath: null,
    }
    renderWithProviders(<ChangeView data={change} now={Date.parse('2026-12-12T12:00:00Z')} initialTab="screens" />)
    expect(await screen.findByTestId('screens-note')).toBeInTheDocument()
    expect(screen.getByRole('tab', { name: /Overview/ })).toBeInTheDocument()
  })
})
