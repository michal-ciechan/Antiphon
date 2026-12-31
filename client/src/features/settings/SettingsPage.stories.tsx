import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { userEvent, within } from 'storybook/test'
import { PEOPLE_ROUTES, storyClient } from '../../shared/chromeSeed'
import { NEVER, status, stubApi, type StubRoutes } from '../../stories/support/stubApi'
import { agentRoutes, BOARDS } from '../agents/agentsSeed'
import {
  API_KEYS, AVAILABILITY, CATALOG, chainsAnswer, CONCURRENCY, CONCURRENCY_REVISIONS, GITHUB_STATUS, MODEL_ROUTING, PINS, PROJECT_READINESS,
  PROJECTS, PROVIDERS, ROLE_POLICY,
  RUNNER_DEFAULT_REVISIONS, RUNNER_DEFAULTS, RUNNER_SETTINGS, RUNNERS, TEMPLATE_GROUPS, TEMPLATES, USAGE,
} from './settingsSeed'
import { SettingsPage } from './SettingsPage'
import { RETENTION_ROUTES } from './taskRetentionSeed'

/** Settings (`/settings?tab=`): one story per tab, then the states where a person has something to fix. */
const meta: Meta<typeof SettingsPage> = {
  title: 'Pages/Settings',
  component: SettingsPage,
  parameters: { layout: 'fullscreen' },
  decorators: [
    (Story, { parameters }) => (
      <QueryClientProvider client={storyClient()}>
        <MemoryRouter initialEntries={[`/settings?tab=${parameters.tab as string}`]}>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj<typeof SettingsPage>

const ROUTES: StubRoutes = {
  'GET /api/settings/templates': TEMPLATES,
  'GET /api/settings/template-groups': TEMPLATE_GROUPS,
  'GET /api/settings/templates/:id/model-routing': MODEL_ROUTING,
  'GET /api/settings/providers': PROVIDERS,
  'GET /api/settings/catalog': CATALOG,
  'GET /api/settings/runners': RUNNER_SETTINGS,
  'GET /api/settings/overrides/history': [],
  'GET /api/projects/readiness': PROJECT_READINESS,
  'GET /api/projects/:id/api-keys': [],
  'GET /api/projects/:id/dispatch-concurrency': CONCURRENCY,
  'GET /api/projects': PROJECTS,
  'GET /api/boards': BOARDS,
  'GET /api/github/repos': [],
  'GET /api/github/status': GITHUB_STATUS,
  'GET /api/api-keys/global': API_KEYS,
  'GET /api/api-keys': API_KEYS,
  'GET /api/dispatch-concurrency': CONCURRENCY,
  'GET /api/dispatch-concurrency/revisions': CONCURRENCY_REVISIONS,
  'GET /api/complexity-chains': chainsAnswer,
  'GET /api/routing-pins': { pins: PINS },
  'GET /api/role-policy': ROLE_POLICY,
  'GET /api/model-availability': AVAILABILITY,
  'GET /api/subscription-usage': USAGE,
  'GET /api/runner-defaults': RUNNER_DEFAULTS,
  'GET /api/runner-defaults/revisions': RUNNER_DEFAULT_REVISIONS,
  'GET /api/session-runners': RUNNERS,
}

const tab = (name: string, more: StubRoutes = {}): Story => ({
  parameters: { tab: name },
  beforeEach: () => stubApi({ ...ROUTES, ...agentRoutes(), ...PEOPLE_ROUTES, ...ROUTES, ...more }),
})
const onPhone = { globals: { viewport: { value: 'iphone12' } } }

/** Workflow templates and their groups: the tab Settings opens on. */
export const Templates: Story = tab('templates')

/** The model providers workflows call directly. */
export const LlmProviders: Story = tab('llm-providers')

/** Three projects; web-console cannot run agents yet, and says why. */
export const Projects: Story = tab('projects')

/** The first run of an instance: no project. */
export const NoProjectsYet: Story = tab('projects', { 'GET /api/projects': [], 'GET /api/projects/readiness': [] })

/** Names of the keys agents get in their environment; values are never shown. */
export const ApiKeys: Story = tab('api-keys')

/** The agent command lines people can start. */
export const AgentTui: Story = tab('agent-tui')

/** Which model does which kind of work, with one model on hold and a pin on Code. */
export const Routing: Story = tab('routing')

/** How many tasks run at once: Code is full, with three waiting. */
export const Concurrency: Story = tab('concurrency')

/** Every server setting, some overridden here, one waiting for a restart. */
export const Configuration: Story = tab('configuration')

/** One runner's overrides: one waiting for its restart and one the runner refused. */
export const ConfigurationOfARunner: Story = tab('configuration&scope=runner:server2')

/** Changing one setting. */
export const ConfigurationOverride: Story = {
  ...tab('configuration&q=MaxRounds'),
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByRole('button', { name: 'Override' }))
    await within(document.body).findByTestId('configuration-override-save')
  },
}

/**
 * CARD-2896: task retention, a tab waiting for a choice between three versions (Suggestions / Task retention). With no suggestion on,
 * Settings has no such tab and opens Templates, as the app does today.
 */
export const TaskRetention: Story = tab('task-retention', RETENTION_ROUTES)

/** GitHub answers and the list of repos is fresh. */
export const Status: Story = tab('status')

/** GitHub refuses the token. */
export const StatusNotConnected: Story = tab('status', {
  'GET /api/github/status': {
    ...GITHUB_STATUS, connected: false, authenticatedAs: null, error: 'GitHub answered 401: the token has expired.',
    repoCache: { count: 48, lastRefreshed: null, isStale: true, ttlMinutes: 60 },
  },
})

/** A tab whose data is still on its way. */
export const RoutingLoading: Story = tab('routing', {
  'GET /api/complexity-chains': NEVER, 'GET /api/role-policy': NEVER, 'GET /api/routing-pins': NEVER, 'GET /api/runner-defaults': NEVER,
  'GET /api/subscription-usage': NEVER,
})

export const ProjectsLoadFailed: Story = tab('projects', { 'GET /api/projects': status(500, { title: 'Server error' }) })

export const ProjectsOnPhone: Story = { ...tab('projects'), ...onPhone }
export const RoutingOnPhone: Story = { ...tab('routing'), ...onPhone }
export const ConfigurationOnPhone: Story = { ...tab('configuration'), ...onPhone }
