import type { Meta, StoryObj } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { useState, type ReactNode } from 'react'
import { MemoryRouter } from 'react-router'
import { createSeed } from '../fake/seed'
import { forceReviewApiMode } from '../reviewApi'
import { ReviewReposPage } from './ReviewReposPage'
import { ReviewTriggerCoveragePage } from './ReviewTriggerPages'
import { RunTriggerDetails } from './RunTriggerDetails'
import { TriggerRuleEditor } from './TriggerRuleEditor'
import { triggerKey } from './useTriggerPolicy'

const when = '2026-12-05T15:00:00Z'
const ruleOrigin = { scope: 'Repo', key: 'widget', source: 'configuration' }
const defaultOrigin = { scope: 'Instance', key: 'default', source: 'default' }
const run = { ...createSeed(Date.parse(when)).runs[0], behindHeadSha: 'ef50a8c81eb', behindSince: when }
const decision = {
  id: 'decision', repositoryId: 'widget', pr: 612, headSha: '12f5bc045', event: 'Opened',
  result: 'StartRun', reason: 'PR matches the start policy', createdAt: when,
  decidingScope: 'Instance', decidingKey: 'default', decidingSource: 'default',
}

function StoryShell({ children }: { children: ReactNode }) {
  const [client] = useState(() => {
    const query = new QueryClient()
    query.setQueryData(triggerKey('repos', 'enrolled'), [{
      repositoryId: 'widget', fullName: 'acme/widget', owner: 'acme', source: 'configuration',
      start: 'Auto', updates: 'Command',
    }])
    query.setQueryData(triggerKey('repos', 'seen'), [{
      repositoryId: 'docs', fullName: 'acme/docs', owner: 'acme', source: 'database', prEvents7d: 12, lastEventAt: when,
    }])
    query.setQueryData(triggerKey('repo-decisions', 'widget'), [decision])
    query.setQueryData(triggerKey('rule', 'repo', 'widget'), { origin: ruleOrigin, settings: { baseBranches: ['main'] } })
    query.setQueryData(triggerKey('inherited', 'repo', 'widget'), {
      effective: { start: 'Auto', updates: 'Auto', includeDrafts: false, updateDebounceSeconds: 120 },
      provenance: Object.fromEntries(['start', 'updates', 'includeDrafts', 'updateDebounceSeconds'].map((field) => [field, defaultOrigin])),
    })
    query.setQueryData(triggerKey('revisions', 'repo', 'widget'), [])
    query.setQueryData(triggerKey('run', run.id), [decision])
    query.setQueryData(triggerKey('coverage'), [{
      kind: 'fallback_poll', eventType: 'pull_request', action: 'edited', reason: 'Missing head',
      count: 4, firstSeen: when, lastSeen: when, fallbackChangedShare: 0.25,
    }])
    return query
  })
  return <QueryClientProvider client={client}><MemoryRouter>{children}</MemoryRouter></QueryClientProvider>
}

const meta: Meta = {
  title: 'Review/Trigger policy',
  parameters: { layout: 'fullscreen' },
  beforeEach: () => { forceReviewApiMode('fake') },
  decorators: [(Story) => <StoryShell><Story /></StoryShell>],
}
export default meta

type Story = StoryObj

export const Repos: Story = { render: () => <ReviewReposPage /> }
export const ConfiguredRule: Story = { render: () => <TriggerRuleEditor scope="repo" ruleKey="widget" /> }
export const BehindRun: Story = { render: () => <RunTriggerDetails run={run} /> }
export const Coverage: Story = { render: () => <ReviewTriggerCoveragePage /> }
