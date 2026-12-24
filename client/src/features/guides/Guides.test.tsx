import { beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { Route, Routes } from 'react-router'
import { server } from '../../test/mocks/server'
import { renderWithProviders } from '../../test/utils'
import type { GuidePromptDto, GuideSetupDto, GuideSetupItemDto, GuidesDto, GuideSummaryDto } from '../../api/guides'
import { Layout } from '../../shared/Layout'
import { NeedsYouList } from '../teamHome/NeedsYouList'
import { GuidePage } from './GuidePage'
import { GuidesPage } from './GuidesPage'
import { BuiltinFlowHint, HomeNextSteps, HomeSetupChecklist } from './HomeNextSteps'

function guide(id: string, title: string, repoScoped: boolean): GuideSummaryDto {
  return {
    id,
    title,
    summary: `${title}: what it sets up.`,
    when: `When you need ${title}.`,
    repoScoped,
    markdownUrl: `http://localhost/byoa/${id}.md`,
    pagePath: `/guides/${id}`,
  }
}

const GUIDES: GuideSummaryDto[] = [
  guide('get-started', 'Get started', false),
  guide('add-a-repo', 'Add a repo', true),
  guide('flows', 'Flows', true),
  guide('notifications', 'Notifications', false),
]

function guides(extra: Partial<GuidesDto> = {}): GuidesDto {
  return {
    guides: GUIDES,
    repos: [
      { repo: 'acme/widgets', flows: 'builtin', flowProblem: null, environments: 0, screens: false },
      { repo: 'acme/shop', flows: 'declared', flowProblem: null, environments: 2, screens: true },
    ],
    canSeeRepos: true,
    yourRepos: [],
    ...extra,
  }
}

/** GitHub #243: a GitHub sign-in that reaches only reviews, which may push to one followed repo and one Antiphon does not follow. */
function reviewsOnly(): GuidesDto {
  return guides({
    repos: [],
    canSeeRepos: false,
    yourRepos: [
      { repo: 'acme/shop', followed: true, flows: 'declared' },
      { repo: 'bob/sandbox', followed: false, flows: 'unknown' },
    ],
  })
}

let writeText: ReturnType<typeof vi.fn>

beforeEach(() => {
  writeText = vi.fn().mockResolvedValue(undefined)
  Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true })
})

describe('GitHub #241: the Guides page', () => {
  it('lists each guide with its description, a Markdown link and a copy prompt, and copies the prompt for the chosen repo', async () => {
    let asked: string | null = null
    server.use(
      http.get('/api/guides', () => HttpResponse.json(guides())),
      http.get('/api/guides/:id/prompt', ({ params, request }) => {
        asked = `${String(params.id)}?${new URL(request.url).searchParams.toString()}`
        const body: GuidePromptDto = {
          id: String(params.id),
          repo: 'acme/widgets',
          prompt: 'I want to configure Antiphon ... Read this guide first and follow it: http://localhost/byoa/flows.md',
          known: ['No flow file at the default branch: the built-in flow (build, code, merge) applies.'],
        }
        return HttpResponse.json(body)
      }),
    )
    renderWithProviders(<GuidesPage />)
    const card = await screen.findByTestId('guide-card-flows')
    expect(within(card).getByText('Flows: what it sets up.')).toBeInTheDocument()
    expect(within(card).getByText('When you need Flows.')).toBeInTheDocument()
    expect(within(card).getByText('1 of 2 repos with their own flows')).toBeInTheDocument()
    expect(within(card).getByRole('link', { name: /Markdown/ })).toHaveAttribute('href', 'http://localhost/byoa/flows.md')
    expect(within(card).getByRole('link', { name: 'Flows' })).toHaveAttribute('href', '/guides/flows')
    expect(screen.getByTestId('guide-card-notifications')).toBeInTheDocument()
    // A person guide takes no repo.
    expect(within(screen.getByTestId('guide-card-notifications')).queryByPlaceholderText('owner/name')).toBeNull()

    const user = userEvent.setup()
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true })
    await user.type(within(card).getByPlaceholderText('owner/name'), 'acme/widgets')
    await user.click(within(card).getByTestId('copy-guide-prompt-flows'))

    await waitFor(() => expect(writeText).toHaveBeenCalledTimes(1))
    expect(asked).toBe('flows?repo=acme%2Fwidgets')
    expect(writeText.mock.calls[0][0]).toContain('/byoa/flows.md')
    const known = await screen.findByTestId('guide-prompt-known-flows')
    expect(within(known).getByText(/the built-in flow \(build, code, merge\) applies/)).toBeInTheDocument()
    expect(within(card).getByTestId('copy-guide-prompt-flows')).toHaveTextContent('Copied')

    // Above the guides, the repos that need one.
    expect(screen.getByTestId('needs-setup')).toHaveTextContent('acme/widgets uses the built-in flow.')
    // What each followed repo has set up, with a way to configure the ones on the built-in flow.
    const widgets = screen.getByTestId('followed-repo-acme/widgets')
    expect(widgets).toHaveTextContent('The built-in flow')
    expect(within(widgets).getByRole('link', { name: 'Configure flows' })).toHaveAttribute('href', '/guides/flows?repo=acme%2Fwidgets')
    expect(screen.getByTestId('followed-repo-acme/shop')).toHaveTextContent('Its own flows')
  })

  it('for a sign-in that reaches only reviews, says nothing about repos it cannot see', async () => {
    server.use(http.get('/api/guides', () => HttpResponse.json(guides({ repos: [], canSeeRepos: false }))))
    renderWithProviders(<GuidesPage />)
    const card = await screen.findByTestId('guide-card-add-a-repo')
    expect(within(card).queryByText(/follows/)).toBeNull()
    expect(screen.queryByTestId('followed-repos')).toBeNull()
  })

  it('GitHub #243: a sign-in that reaches only reviews picks one of its own repos on /guides/flows, marked whether Antiphon follows it', async () => {
    let asked: string | null = null
    server.use(
      http.get('/api/guides', () => HttpResponse.json(reviewsOnly())),
      http.get('/api/byoa/guides/:area', () => new HttpResponse('# Configuration guide: flows\n\n## The file\n\nOne file per flow.', {
        headers: { 'Content-Type': 'text/markdown' },
      })),
      http.get('/api/guides/:id/prompt', ({ params, request }) => {
        asked = `${String(params.id)}?${new URL(request.url).searchParams.toString()}`
        const body: GuidePromptDto = {
          id: String(params.id),
          repo: 'bob/sandbox',
          prompt: 'I want to configure Antiphon ... No flow file at the default branch',
          known: ['Antiphon has seen no change on bob/sandbox in the last 30 days.', 'No flow file at the default branch: the built-in flow (build, code, merge) applies.'],
        }
        return HttpResponse.json(body)
      }),
    )
    window.history.pushState({}, '', '/guides/flows')
    renderWithProviders(
      <Routes>
        <Route path="/guides/:id" element={<GuidePage />} />
      </Routes>,
    )
    const user = userEvent.setup()
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true })
    const box = await screen.findByPlaceholderText('owner/name')
    // Two repos of their own: none is picked for them.
    expect(box).toHaveValue('')
    await user.click(box)
    expect(await screen.findByText('Your repos, followed by Antiphon')).toBeInTheDocument()
    expect(screen.getByText('Your repos, not followed yet')).toBeInTheDocument()
    await user.click(screen.getByRole('option', { name: 'bob/sandbox' }))
    expect(box).toHaveValue('bob/sandbox')
    await user.click(screen.getByTestId('copy-guide-prompt-flows'))

    await waitFor(() => expect(writeText).toHaveBeenCalledTimes(1))
    expect(asked).toBe('flows?repo=bob%2Fsandbox')
    const known = await screen.findByTestId('guide-prompt-known-flows')
    expect(within(known).getByText(/No flow file at the default branch/)).toBeInTheDocument()
    window.history.pushState({}, '', '/')
  })

  it('GitHub #243: the Guides page lists your repos for a sign-in that reaches only reviews, each with the guide to start from', async () => {
    server.use(http.get('/api/guides', () => HttpResponse.json(reviewsOnly())))
    renderWithProviders(<GuidesPage />)
    const yours = await screen.findByTestId('your-repos')
    const shop = within(yours).getByTestId('your-repo-acme/shop')
    expect(shop).toHaveTextContent('Antiphon follows it.')
    expect(within(shop).getByRole('link', { name: 'Configure flows' })).toHaveAttribute('href', '/guides/flows?repo=acme%2Fshop')
    const sandbox = within(yours).getByTestId('your-repo-bob/sandbox')
    expect(sandbox).toHaveTextContent('Antiphon does not follow it yet.')
    expect(within(sandbox).getByRole('link', { name: 'Add it' })).toHaveAttribute('href', '/guides/add-a-repo?repo=bob%2Fsandbox')
    // Still nothing about the repos Antiphon follows that this sign-in cannot see.
    expect(screen.queryByTestId('followed-repos')).toBeNull()
  })

  it('shows one guide rendered from its Markdown with the copy prompt', async () => {
    server.use(
      http.get('/api/guides', () => HttpResponse.json(guides())),
      http.get('/api/byoa/guides/:area', ({ params }) =>
        new HttpResponse(`# Configuration guide: ${String(params.area)}\n\nFlows: what it sets up.\n\n## How to use this guide\n\nYou are a coding agent.\n\n## The file\n\nOne file per flow.`, {
          headers: { 'Content-Type': 'text/markdown' },
        })),
    )
    window.history.pushState({}, '', '/guides/flows?repo=acme%2Fwidgets')
    renderWithProviders(
      <Routes>
        <Route path="/guides/:id" element={<GuidePage />} />
      </Routes>,
    )
    const markdown = await screen.findByTestId('guide-markdown')
    await waitFor(() => expect(within(markdown).getByText('The file')).toBeInTheDocument())
    // The page shows the title and summary itself; the agent's instructions stay in the Markdown and the prompt.
    expect(within(markdown).queryByText('How to use this guide')).toBeNull()
    expect(within(markdown).queryByText('Configuration guide: flows')).toBeNull()
    expect(within(markdown).queryByText('Flows: what it sets up.')).toBeNull()
    expect(await screen.findByText('Flows: what it sets up.')).toBeInTheDocument()
    // ?repo= picks the repo for the copy prompt.
    expect(screen.getByPlaceholderText('owner/name')).toHaveValue('acme/widgets')
    expect(screen.getByTestId('copy-guide-prompt-flows')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /flows\.md/ })).toHaveAttribute('href', 'http://localhost/byoa/flows.md')
    window.history.pushState({}, '', '/')
  })
})

describe('GitHub #241: help on every page', () => {
  it('the menu links the Guides page', async () => {
    renderWithProviders(<Layout />)
    expect(await screen.findByRole('link', { name: 'Guides' })).toHaveAttribute('href', '/guides')
  })
})

describe('GitHub #241: home empty states link their guides', () => {
  it('with no repo followed, offers Add a repo (one click to the guide)', async () => {
    server.use(http.get('/api/guides', () => HttpResponse.json(guides({ repos: [] }))))
    renderWithProviders(<HomeNextSteps />)
    const steps = await screen.findByTestId('home-next-steps')
    expect(within(steps).getByText('Antiphon is not following any repo yet')).toBeInTheDocument()
    expect(within(steps).getByRole('link', { name: 'Add a repo' })).toHaveAttribute('href', '/guides/add-a-repo')
    expect(within(steps).getByRole('link', { name: 'All guides' })).toHaveAttribute('href', '/guides')
  })

  it('for a sign-in that reaches only reviews, explains Needs me and links Get started', async () => {
    server.use(http.get('/api/guides', () => HttpResponse.json(guides({ repos: [], canSeeRepos: false }))))
    renderWithProviders(<HomeNextSteps />)
    const steps = await screen.findByTestId('home-next-steps')
    expect(within(steps).getByText('New to Antiphon?')).toBeInTheDocument()
    expect(within(steps).getByRole('link', { name: 'Get started' })).toHaveAttribute('href', '/guides/get-started')
    expect(within(steps).getByRole('link', { name: 'Add a repo' })).toHaveAttribute('href', '/guides/add-a-repo')
    expect(screen.queryByTestId('home-your-repos')).toBeNull()
  })

  it('GitHub #243: for a sign-in that reaches only reviews, names the repos it can push to', async () => {
    server.use(http.get('/api/guides', () => HttpResponse.json(reviewsOnly())))
    renderWithProviders(<HomeNextSteps />)
    expect(await screen.findByTestId('home-your-repos')).toHaveTextContent('You can push to acme/shop, bob/sandbox')
  })

  it('says nothing once repos are followed, and names the repos still on the built-in flow', async () => {
    server.use(http.get('/api/guides', () => HttpResponse.json(guides())))
    const { queryClient } = renderWithProviders(
      <>
        <HomeNextSteps />
        <BuiltinFlowHint />
      </>,
    )
    const hint = await screen.findByTestId('builtin-flow-hint')
    expect(hint).toHaveTextContent('acme/widgets uses the built-in flow (build, code review, merge).')
    expect(within(hint).getByRole('link', { name: 'Configure flows' })).toHaveAttribute('href', '/guides/flows?repo=acme%2Fwidgets')
    expect(queryClient.getQueryData(['guides'])).toBeTruthy()
    expect(screen.queryByTestId('home-next-steps')).toBeNull()
  })

  it('an empty list says what will show up there', async () => {
    server.use(
      http.get('/api/needs-me', () => HttpResponse.json({ login: 'alice', displayName: null, isOperator: false, teams: [], lens: 'me', items: [],
        fleet: null, count: 0, generatedAt: '2026-12-13T12:00:00Z' })),
      http.get('/api/inbox', () => HttpResponse.json([])),
      http.get('/api/push/config', () => HttpResponse.json({ enabled: false, publicKey: null })),
    )
    renderWithProviders(<NeedsYouList now={Date.parse('2026-12-13T12:00:00Z')} />)
    const help = await screen.findByText(/Reviews to decide, fixes, questions from agents/)
    expect(within(help).getByRole('link', { name: 'Get started' })).toHaveAttribute('href', '/guides/get-started')
  })
})

function setup(done: Partial<Record<GuideSetupItemDto['id'], boolean>> = {}, dismissed = false): GuideSetupDto {
  const item = (id: GuideSetupItemDto['id'], title: string, guidePath: string): GuideSetupItemDto => ({
    id,
    title,
    done: done[id] ?? false,
    detail: done[id] ? `${title}: done.` : `${title}: not yet.`,
    guidePath,
  })
  return {
    items: [
      item('repo', 'A repo followed', '/guides/add-a-repo'),
      item('flows', 'Its own flows', '/guides/flows?repo=acme%2Fshop'),
      item('notifications', 'Notifications on', '/guides/notifications'),
      item('byoa', 'A BYOA key made', '/guides/agents-and-runners'),
    ],
    dismissed,
  }
}

describe('GitHub #244: the first-day Set up checklist', () => {
  it('a new sign-in sees four unticked items, each linking its guide, and dismissing it is stored on the server', async () => {
    let sent: unknown = null
    server.use(
      http.get('/api/guides/setup', () => HttpResponse.json(setup())),
      http.put('/api/guides/setup', async ({ request }) => {
        sent = await request.json()
        return HttpResponse.json(setup({}, true))
      }),
    )
    renderWithProviders(<HomeSetupChecklist />)
    const list = await screen.findByTestId('setup-checklist')
    expect(list).toHaveTextContent('0 of 4 done')
    for (const id of ['repo', 'flows', 'notifications', 'byoa']) expect(screen.getByTestId(`setup-item-${id}`)).toHaveAttribute('data-done', 'false')
    expect(within(list).getByRole('link', { name: 'A repo followed' })).toHaveAttribute('href', '/guides/add-a-repo')
    expect(within(list).getByRole('link', { name: 'Its own flows' })).toHaveAttribute('href', '/guides/flows?repo=acme%2Fshop')
    expect(within(list).getByRole('link', { name: 'Notifications on' })).toHaveAttribute('href', '/guides/notifications')
    expect(within(list).getByRole('link', { name: 'A BYOA key made' })).toHaveAttribute('href', '/guides/agents-and-runners')

    await userEvent.setup().click(screen.getByRole('button', { name: 'Dismiss the Set up checklist' }))
    await waitFor(() => expect(screen.queryByTestId('setup-checklist')).toBeNull())
    expect(sent).toEqual({ dismissed: true })
  })

  it('ticks what is done (a followed repo with its own flows) and hides once every item is', async () => {
    server.use(http.get('/api/guides/setup', () => HttpResponse.json(setup({ repo: true, flows: true }))))
    const { queryClient } = renderWithProviders(<HomeSetupChecklist />)
    const list = await screen.findByTestId('setup-checklist')
    expect(list).toHaveTextContent('2 of 4 done')
    expect(screen.getByTestId('setup-item-repo')).toHaveAttribute('data-done', 'true')
    expect(screen.getByTestId('setup-item-flows')).toHaveAttribute('data-done', 'true')
    expect(screen.getByTestId('setup-item-byoa')).toHaveAttribute('data-done', 'false')

    queryClient.setQueryData(['guides', 'setup'], setup({ repo: true, flows: true, notifications: true, byoa: true }))
    await waitFor(() => expect(screen.queryByTestId('setup-checklist')).toBeNull())
  })

  it('stays hidden once the person dismissed it', async () => {
    server.use(http.get('/api/guides/setup', () => HttpResponse.json(setup({}, true))))
    const { queryClient } = renderWithProviders(<HomeSetupChecklist />)
    await waitFor(() => expect(queryClient.getQueryData(['guides', 'setup'])).toBeTruthy())
    expect(screen.queryByTestId('setup-checklist')).toBeNull()
  })
})
