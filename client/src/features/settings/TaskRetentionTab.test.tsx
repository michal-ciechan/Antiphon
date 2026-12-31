import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { SuggestionContext } from '../../shared/suggestions'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, userEvent } from '../../test/utils'
import { SettingsPage } from './SettingsPage'
import { RETENTION_ARCHIVES, RETENTION_OVERVIEW, restorePreview } from './taskRetentionSeed'

// CARD-2896: the task retention tab is three suggestions behind switches. With every switch off, Settings is today's.
vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }))

let reads = 0

function show(on: string[]) {
  return renderWithProviders(
    <SuggestionContext.Provider value={new Set(on)}>
      <SettingsPage />
    </SuggestionContext.Provider>,
  )
}

describe('CARD-2896 task retention suggestions', () => {
  beforeEach(() => {
    reads = 0
    server.use(
      http.get('/api/task-retention/overview', () => {
        reads += 1
        return HttpResponse.json(RETENTION_OVERVIEW)
      }),
      http.get('/api/operator/task-retention/archives', () => HttpResponse.json(RETENTION_ARCHIVES)),
      http.post('/api/operator/task-retention/restore', async ({ request }) => HttpResponse.json(restorePreview(await request.json()))),
    )
    window.history.pushState({}, '', '/settings?tab=task-retention')
  })

  afterEach(() => {
    window.history.pushState({}, '', '/')
  })

  it('has no tab and reads nothing while every switch is off', async () => {
    show([])
    expect(await screen.findByRole('tab', { name: 'Templates', selected: true })).toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: 'Task retention' })).not.toBeInTheDocument()
    expect(reads).toBe(0)
  })

  it('numbers: the counts, the reasons in words and a restore preview with its adjustments', async () => {
    show(['task-retention-numbers'])
    expect(await screen.findByTestId('task-retention-numbers')).toBeInTheDocument()
    expect(screen.getByRole('tab', { name: 'Task retention', selected: true })).toBeInTheDocument()
    expect(screen.getByText('412')).toBeInTheDocument()
    expect(screen.getByText('A queued session message still names it')).toBeInTheDocument()
    await userEvent.click(screen.getAllByRole('button', { name: 'Restore preview' })[0])
    expect(await screen.findByText(/would come back with their old ids/)).toBeInTheDocument()
    expect(screen.getByText(/2 AgentTaskDecisionQuestions row\(s\) stay out/)).toBeInTheDocument()
    expect(screen.getByText(/Restore the tree of that task first/)).toBeInTheDocument()
  })

  it('path: opens on the marked trees and shows the reasons from the kept badge', async () => {
    show(['task-retention-path'])
    expect(await screen.findByTestId('task-retention-path')).toBeInTheDocument()
    expect(screen.getByText(/Telegram outbound: retry with jitter/)).toBeInTheDocument()
    await userEvent.click(screen.getByText(/35 kept, something still uses them/))
    expect(screen.getByText('A task in it is still running')).toBeInTheDocument()
  })

  it('find: shows the newest archive first, refuses a restored one and searches by card', async () => {
    show(['task-retention-find'])
    expect(await screen.findByTestId('task-retention-find')).toBeInTheDocument()
    expect(await screen.findByText(/would come back with their old ids/)).toBeInTheDocument()
    await userEvent.type(screen.getByRole('textbox', { name: 'Find a tree' }), 'CARD-2588')
    expect(screen.getByText('1 found')).toBeInTheDocument()
    await userEvent.clear(screen.getByRole('textbox', { name: 'Find a tree' }))
    await userEvent.type(screen.getByRole('textbox', { name: 'Find a tree' }), RETENTION_ARCHIVES[5].rootTaskId.slice(0, 8))
    await userEvent.click(screen.getByRole('button', { name: /restored/ }))
    expect(await screen.findByText('It would refuse: AlreadyRestored')).toBeInTheDocument()
  })
})
