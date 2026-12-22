import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import { storyClient } from '../../shared/chromeSeed'
import { NEVER, status, stubApi } from '../../stories/support/stubApi'
import { byoaContextReset } from '../byoa/byoaSeed'
import { GuidePage } from './GuidePage'
import { GuidesPage } from './GuidesPage'
import { REPOS, seedGuides } from './guidesSeed'

/** The Guides page and one guide (the header's help icon). The first-day walkthrough through them is in Scenarios/J9. */
const meta: Meta = {
  title: 'Pages/Guides',
  parameters: { layout: 'fullscreen' },
  beforeEach: () => byoaContextReset,
}
export default meta

type Story = StoryObj

function at(path: string, client = storyClient()) {
  return (
    <QueryClientProvider client={client}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route path="/guides" element={<GuidesPage />} />
          <Route path="/guides/:id" element={<GuidePage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>
  )
}

/** For an operator: which followed repos still need a guide, then the guides. */
export const ForAnOperator: Story = { render: () => at('/guides', seedGuides(storyClient())) }

/** For someone whose sign-in reaches only reviews: their own repos, one followed and one not. */
export const ForANewcomer: Story = {
  render: () => at('/guides', seedGuides(storyClient(), {
    repos: [], canSeeRepos: false,
    yourRepos: [{ repo: REPOS[1].repo, followed: true, flows: 'declared' }, { repo: 'lumen/onboarding', followed: false,
      flows: 'unknown' }],
  })),
}

export const Loading: Story = { beforeEach: () => stubApi({ 'GET /api/guides': NEVER }), render: () => at('/guides') }

export const LoadFailed: Story = { beforeEach: () => stubApi({ 'GET /api/guides': status(500, { title: 'Server error' }) }),
  render: () => at('/guides') }

/** One guide, with the prompt to copy for your own agent. */
export const OneGuide: Story = { render: () => at('/guides/add-a-repo', seedGuides(storyClient())) }

/** A link to a guide that is not there. */
export const NoSuchGuide: Story = {
  beforeEach: () => stubApi({ 'GET /api/byoa/guides/:area': status(404) }),
  render: () => at('/guides/billing', seedGuides(storyClient())),
}

export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: () => at('/guides', seedGuides(storyClient())) }

export const OneGuideOnPhone: Story = {
  globals: { viewport: { value: 'iphone12' } },
  render: () => at('/guides/add-a-repo', seedGuides(storyClient())),
}
