import { describe, expect, it } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { server } from '../../test/mocks/server'
import { MOUNT, renderWithProviders } from '../../test/utils'
import type { MyChangeDto } from '../../api/changes'
import type { ChangeViewDto, FlowStripDto, PlanRevisionDto, TeamFlowDto } from '../../api/flows'
import { changePageLink, changeQuery } from '../../api/flows'
import { MyChangesPane } from '../teamHome/MyChangesPane'
import { RunChangePanel } from '../teamHome/RunChangePanel'
import { CardFlowLine } from './CardFlowLine'
import { ChangeView } from './ChangeViewerPage'
import { PlanReviewPanel } from './PlanReviewPanel'
import { StageStrip } from './StageStrip'
import { stageTooltip } from './stageVisuals'
import { TeamFlowPane } from './TeamFlowPane'

const NOW = Date.parse('2026-12-12T12:00:00Z')

export function strip(overrides: Partial<FlowStripDto> = {}): FlowStripDto {
  return {
    flow: 'feature', revision: 'abc123def456', layer: 'repo', source: 'rules', reason: "match hints of 'feature': title 'add'", unsure: false,
    stages: [
      { id: 'shape', label: 'Shape', review: null, state: 'done', advisory: false, detail: null, waitingOn: null },
      { id: 'architecture', label: 'Architecture review', review: 'architecture', state: 'waiting', advisory: false, detail: 'require-person: paths **/Migrations/**', waitingOn: '@arch' },
      { id: 'ui', label: 'UI review', review: 'ui', state: 'skipped', advisory: true, detail: 'when: paths client/** did not match', waitingOn: null },
      { id: 'code', label: 'Code review', review: 'code', state: 'not-reached', advisory: false, detail: null, waitingOn: null },
      { id: 'merge', label: 'Merge', review: null, state: 'not-reached', advisory: false, detail: null, waitingOn: null },
    ],
    current: 'architecture', waitingOnPerson: true, problems: [], ...overrides,
  }
}

function view(overrides: Partial<ChangeViewDto> = {}): ChangeViewDto {
  return {
    title: 'Add the lease table', repo: 'acme/widgets', prNumber: 7, url: 'https://github.com/acme/widgets/pull/7', cardId: null, cardIdentifier: null,
    runId: 'r7', taskId: null, ownerLogin: 'bob', strip: strip(),
    flow: {
      id: 'f1', repo: 'acme/widgets', prNumber: 7, cardId: null, flow: 'feature', layer: 'repo', location: '.antiphon/flows/feature.yaml', revision: 'abc123def456',
      source: 'rules', reason: "match hints of 'feature'", unsure: false, flows: ['feature', 'hotfix'], problems: [], classifiedAt: '2026-12-12T11:00:00Z',
    },
    architecture: [],
    architectureGate: {
      stageId: 'architecture', requirePerson: true, why: 'paths **/Migrations/** matched src/Migrations/1.cs', approverTeams: [], approverUsers: ['arch'],
      viewerCanApprove: true, state: 'waiting',
    },
    planPath: null,
    ...overrides,
  }
}

describe('GitHub #237: the stage strip', () => {
  it('draws each stage with its state, a skipped stage struck through and an advisory stage marked', () => {
    renderWithProviders(<StageStrip strip={strip()} />)
    const s = screen.getByTestId('stage-strip')
    expect(s).toHaveAttribute('data-current', 'architecture')
    expect(within(s).getByTestId('stage-shape')).toHaveAttribute('data-state', 'done')
    expect(within(s).getByTestId('stage-architecture')).toHaveAttribute('data-state', 'waiting')
    expect(within(s).getByTestId('stage-ui')).toHaveAttribute('data-state', 'skipped')
    expect(within(s).getByTestId('stage-ui')).toHaveStyle({ textDecoration: 'line-through' })
    expect(within(s).getByTestId('stage-code')).toHaveAttribute('data-state', 'not-reached')
    expect(within(s).getByTestId('stage-strip-flow')).toHaveTextContent('feature')
    expect(within(s).getByLabelText(/Architecture review: Waiting on a person · waiting on @arch/)).toBeInTheDocument()
  })

  it('marks an unsure pick and lists flow file problems', () => {
    renderWithProviders(<StageStrip strip={strip({ unsure: true, source: 'default', problems: ['feature.yaml: stage x has no id'] })} />)
    expect(screen.getByTestId('stage-strip-flow')).toHaveTextContent('feature (unsure)')
    expect(screen.getByTestId('stage-strip-problems')).toHaveTextContent('1 flow file problem')
  })

  it('says an advisory stage never blocks', () => {
    expect(stageTooltip(strip().stages[2])).toContain('advisory, never blocks the merge')
  })

  it('names a change by run, PR or card', () => {
    expect(changeQuery({ repo: 'acme/w', pr: 3 })).toBe('repo=acme%2Fw&pr=3')
    expect(changePageLink({ card: 'c1' })).toBe('/changes?card=c1')
  })
})

describe('GitHub #237: the strip on every surface', () => {
  it('shows the same strip on My changes and the review run', async () => {
    const item = {
      repo: 'acme/widgets', prNumber: 7, title: 'Add the lease table', url: null, runId: 'r7', stage: 'Review', status: 'Running', waitingOn: 'review',
      waitingOnDetail: null, openFindings: 0, openBlockers: 0, failedChecks: [], pendingChecks: 0, authored: true, builtBy: null, latestFix: null,
      canFix: false, updatedAt: '2026-12-12T11:00:00Z', strip: strip(),
    } as MyChangeDto
    server.use(
      http.get('/api/my-changes', () => HttpResponse.json({ login: 'bob', items: [item], generatedAt: '2026-12-12T12:00:00Z' })),
      http.get('/api/review-runs/r7/change', () =>
        HttpResponse.json({ runId: 'r7', repo: 'acme/widgets', prNumber: 7, headRef: 'x', builtBy: null, fixes: [], openFindings: 0, canFix: false, cannotFixReason: null, strip: strip() })),
    )
    renderWithProviders(
      <>
        <MyChangesPane now={NOW} />
        <RunChangePanel runId="r7" now={NOW} />
      </>,
    )
    await waitFor(() => expect(screen.getAllByTestId('stage-strip')).toHaveLength(2))
    const [mine, run] = screen.getAllByTestId('stage-strip')
    const states = (el: HTMLElement) => within(el).getAllByTestId(/^stage-(?!strip)/).map((b) => `${b.dataset.testid}:${b.dataset.state}`)
    expect(states(mine)).toEqual(states(run))
    expect(screen.getByTestId('run-change-panel')).toHaveTextContent('Change page')
  })

  it("shows the card's strip and sets its flow field", async () => {
    let put: unknown = null
    server.use(
      http.get('/api/changes/view', ({ request }) => {
        expect(new URL(request.url).searchParams.get('card')).toBe('c1')
        return HttpResponse.json(view({ cardId: 'c1' }))
      }),
      http.put('/api/changes/flow', async ({ request }) => {
        put = await request.json()
        return HttpResponse.json(view().flow)
      }),
    )
    renderWithProviders(<CardFlowLine cardId="c1" />)
    const line = await screen.findByTestId('card-flow')
    expect(within(line).getByTestId('stage-strip')).toHaveAttribute('data-flow', 'feature')
    await userEvent.click(within(line).getByRole('textbox', { name: 'Card flow' }))
    await userEvent.click(await screen.findByRole('option', { name: 'hotfix' }))
    await waitFor(() => expect(put).toEqual({ cardId: 'c1', flow: 'hotfix' }))
  })
})

describe('GitHub #237: the change page', () => {
  it('shows why the flow was picked and lets the approver approve the architecture', async () => {
    let posted: Record<string, unknown> | null = null
    server.use(
      http.post('/api/changes/architecture', async ({ request }) => {
        posted = (await request.json()) as Record<string, unknown>
        return HttpResponse.json({ id: 'a1', stageId: 'architecture', reviewer: 'person', actor: 'arch', decision: 'approved', requirePerson: true, reason: '', summary: null, planPath: null, planRevision: null, createdAt: '2026-12-12T12:00:00Z' })
      }),
    )
    renderWithProviders(<ChangeView data={view()} now={NOW} />)
    expect(screen.getByTestId('change-flow')).toHaveTextContent("Picked by match hints: match hints of 'feature'")
    const arch = screen.getByTestId('change-architecture')
    expect(arch).toHaveTextContent('A person approves (paths **/Migrations/** matched src/Migrations/1.cs): @arch.')
    expect(within(arch).getByRole('button', { name: 'Request changes' })).toBeDisabled()
    await userEvent.click(within(arch).getByRole('button', { name: 'Approve architecture' }))
    await waitFor(() => expect(posted).toMatchObject({ repo: 'acme/widgets', prNumber: 7, decision: 'approved', stageId: 'architecture' }))
  })

  it('hides the decision buttons from someone who may not approve, and explains an unsure pick', () => {
    const data = view({
      architectureGate: { ...view().architectureGate!, viewerCanApprove: false },
      flow: { ...view().flow!, unsure: true, source: 'default' },
    })
    renderWithProviders(<ChangeView data={data} now={NOW} />)
    expect(screen.queryByRole('button', { name: 'Approve architecture' })).not.toBeInTheDocument()
    expect(screen.getByTestId('change-flow')).toHaveTextContent('The classifier was unsure')
  })

  it('shows recorded reviews and the advisory UI stage', () => {
    const base = strip()
    const data = view({
      strip: { ...base, stages: base.stages.map((s) => (s.id === 'ui' ? { ...s, state: 'done', detail: 'Advisory: never blocks the merge.' } : s)) },
      architecture: [
        { id: 'a1', stageId: 'architecture', reviewer: 'rules', actor: 'antiphon', decision: 'approved', requirePerson: false, reason: '', summary: 'no model read the plan', planPath: null, planRevision: 'abcdef0123', createdAt: '2026-12-12T11:00:00Z' },
      ],
    })
    renderWithProviders(<ChangeView data={data} now={NOW} />)
    expect(screen.getByTestId('architecture-review')).toHaveTextContent('Rule at plan abcdef0123')
    expect(screen.getByTestId('change-ui')).toHaveTextContent('Advisory: never blocks the merge.')
  })
})

describe('GitHub #237: the Team flow pane', () => {
  it('counts changes per stage, waiting on a person apart', async () => {
    const data: TeamFlowDto = {
      lens: 'team', team: null, repo: null, changes: 3, waitingOnPerson: 1, repos: ['acme/widgets'], teams: ['core'], generatedAt: '2026-12-12T12:00:00Z',
      flows: [
        {
          flow: 'feature', changes: 3,
          stages: [
            { id: 'architecture', label: 'Architecture review', review: 'architecture', count: 2, waitingOnPerson: 1, failed: 0 },
            { id: 'code', label: 'Code review', review: 'code', count: 1, waitingOnPerson: 0, failed: 1 },
          ],
        },
      ],
    }
    const asked: string[] = []
    server.use(
      http.get('/api/team-flow', ({ request }) => {
        asked.push(new URL(request.url).search)
        return HttpResponse.json(data)
      }),
    )
    renderWithProviders(<TeamFlowPane />)
    const pane = await screen.findByTestId('team-flow-feature')
    expect(screen.getByTestId('team-flow-pane')).toHaveTextContent('1 waiting on a person')
    expect(within(pane).getByTestId('team-flow-stage-architecture')).toHaveAttribute('aria-label', 'Architecture review: 2 changes here · 1 waiting on a person')
    expect(within(pane).getByTestId('team-flow-stage-code')).toHaveAttribute('aria-label', 'Code review: 1 change here · 1 failed')
    await userEvent.click(screen.getByText('Me'))
    await waitFor(() => expect(asked.at(-1)).toBe('?lens=me'))
  })
})

describe('GitHub #237: plan iteration', () => {
  it('adds a section comment, sends it to an agent and shows the diff between revisions', async () => {
    const revisions: PlanRevisionDto[] = [
      { sha: 'bbbbbbbbbbbb', author: 'agent', at: '2026-12-12T11:50:00Z', subject: 'docs: revise per review comments' },
      { sha: 'aaaaaaaaaaaa', author: 'dana', at: '2026-12-12T10:00:00Z', subject: 'plan v1' },
    ]
    let comments: { id: string; file: string; section: string; revision: string | null; body: string; author: string; state: string; taskId: string | null; createdAt: string }[] = []
    let added: unknown = null
    let sent: unknown = null
    server.use(
      http.get('/api/plans/revisions', () => HttpResponse.json(revisions)),
      http.get('/api/plan-reviews/comments', () => HttpResponse.json(comments)),
      http.post('/api/plan-reviews/comments', async ({ request }) => {
        added = await request.json()
        comments = [{ id: 'c1', file: 'p.md', section: 'Data', revision: 'bbbbbbbbbbbb', body: 'One table.', author: 'dana', state: 'open', taskId: null, createdAt: '2026-12-12T11:55:00Z' }]
        return HttpResponse.json(comments[0])
      }),
      http.post('/api/plan-reviews/send', async ({ request }) => {
        sent = await request.json()
        comments = comments.map((c) => ({ ...c, state: 'sent' }))
        return HttpResponse.json({ taskId: 't1', comments: 1, mode: 'fresh' }, { status: 201 })
      }),
      http.get('/api/plans/diff', ({ request }) => {
        const q = new URL(request.url).searchParams
        expect([q.get('from'), q.get('to')]).toEqual(['aaaaaaaaaaaa', 'bbbbbbbbbbbb'])
        return HttpResponse.json({ file: 'p.md', from: 'aaaaaaaaaaaa', to: 'bbbbbbbbbbbb', diff: '@@ -1 +1 @@\n-Two tables.\n+One table.' })
      }),
    )
    renderWithProviders(<PlanReviewPanel path={null} file="p.md" sections={['', 'Data']} defaultSection="Data" opened onToggle={() => {}} now={NOW} />)
    expect(await screen.findByTestId('plan-diff', {}, MOUNT)).toHaveTextContent('+One table.')
    await userEvent.type(screen.getByRole('textbox', { name: 'Comment' }), 'One table.')
    await userEvent.click(screen.getByRole('button', { name: 'Add comment' }))
    await waitFor(() => expect(added).toEqual({ path: null, file: 'p.md', section: 'Data', body: 'One table.', revision: 'bbbbbbbbbbbb' }))
    await userEvent.click(await screen.findByRole('button', { name: 'Send 1 comment to an agent' }))
    await waitFor(() => expect(sent).toEqual({ path: null, file: 'p.md', note: null }))
    expect(await screen.findByTestId('plan-comments-sent')).toHaveTextContent('Sent 1 comment')
  })
})
