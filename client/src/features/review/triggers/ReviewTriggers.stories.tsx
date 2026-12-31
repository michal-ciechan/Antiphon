import type { Meta, StoryObj } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { useState, type ReactNode } from 'react'
import { MemoryRouter, Route, Routes } from 'react-router'
import { createSeed } from '../fake/seed'
import { forceReviewApiMode } from '../reviewApi'
import type { TriggerExplanation, TriggerRule, TriggerRuleOrigin, TriggerRuleSettings } from '../../../api/reviewEngine'
import { stubApi } from '../../../stories/support/stubApi'
import { ReviewReposPage, TriggerExplanationDetails } from './ReviewReposPage'
import { ReviewTeamPage, ReviewTriggerCoveragePage } from './ReviewTriggerPages'
import { RunTriggerDetails } from './RunTriggerDetails'
import { TriggerPathEditor } from './TriggerPathEditor'
import { TriggerRuleEditor } from './TriggerRuleEditor'
import { pathEntryDraft } from './triggerPaths'
import { triggerKey } from './useTriggerPolicy'

const when = '2026-12-05T15:00:00Z'
const ruleOrigin = { scope: 'Repo', key: 'widget', source: 'configuration' }
const defaultOrigin = { scope: 'Instance', key: 'default', source: 'default' }
const team = { scope: 'Team', key: 'acme/payments', source: 'database', revision: 3 }
const override = {
  id: 'skip', repo: 'acme/widget', repositoryId: 'widget', pr: 612, rule: team, actor: 'alice',
  fields: ['allowSkipLabel'], reason: 'Reviewed in pairing', createdAt: when,
}
const explanation: TriggerExplanation = {
  result: 'Ignore', reason: 'Review skipped', needsChangedPaths: false,
  effective: { start: 'Auto', allowSkipLabel: false },
  provenance: { start: team, allowSkipLabel: team }, locks: { allowSkipLabel: team },
  conflicts: [{ field: 'start', firstTeam: 'acme/platform', secondTeam: team.key, winner: team.key }],
  overrides: [override],
  files: [
    { file: 'docs/guide.md', matchedPathRuleIndex: 0, pathRule: ruleOrigin, start: 'Off', updates: 'Off' },
    { file: 'services/payments/refund.cs', matchedPathRuleIndex: 1, pathRule: team, start: 'Auto', updates: 'Auto',
      owners: { teams: ['@acme/payments'], users: ['alice'], source: 'CODEOWNERS (.github/CODEOWNERS)' } },
  ],
  decidingFiles: { start: 'services/payments/refund.cs' },
  filesCutShort: true,

}
const run = { ...createSeed(Date.parse(when)).runs[0], behindHeadSha: 'ef50a8c81eb', behindSince: when,
  triggerPolicyReason: 'Review skipped by alice: Reviewed in pairing\nReview updates paused by bob' }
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
      start: 'Auto', updates: 'Command', layerTeam: team.key, layerTeamSource: '.github/CODEOWNERS',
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
    query.setQueryData(triggerKey('rule', 'team', team.key), {
      origin: team, settings: { start: 'Auto', allowSkipLabel: false, lockedFields: ['allowSkipLabel'], appliesTo: ['layer', 'owners'] },
    })
    query.setQueryData(triggerKey('inherited', 'team', team.key), {
      effective: { updates: 'Command' }, provenance: { updates: defaultOrigin }, locks: { updates: defaultOrigin },
    })
    query.setQueryData(triggerKey('revisions', 'team', team.key), [])
    query.setQueryData(triggerKey('overrides', 'team', team.key), [override, {
      ...override, id: 'user', pr: null, userLogin: 'bob', actor: 'bob', fields: ['start'],
      reason: 'Reviewed offline', removedAt: when, removedBy: 'bob',
    }])
    query.setQueryData(triggerKey('rule', 'user', 'alice'), {
      origin: { scope: 'User', key: 'alice', source: 'database' }, settings: { updates: 'Off', appliesTo: ['owners'] },
    })
    query.setQueryData(triggerKey('inherited', 'user', 'alice'), {
      effective: { updates: 'Command' }, provenance: { updates: defaultOrigin }, locks: { updates: defaultOrigin },
    })
    query.setQueryData(triggerKey('revisions', 'user', 'alice'), [])
    query.setQueryData(triggerKey('run', run.id), [decision])
    query.setQueryData(triggerKey('coverage'), [{
      kind: 'fallback_poll', eventType: 'pull_request', action: 'edited', reason: 'Missing head',
      count: 4, firstSeen: when, lastSeen: when, fallbackChangedShare: 0.25,
    }])
    return query
  })
  return <QueryClientProvider client={client}><MemoryRouter initialEntries={["/reviews/teams/acme/payments"]}>{children}</MemoryRouter></QueryClientProvider>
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

export const TeamRule: Story = {
  render: () => <Routes><Route path="/reviews/teams/:org/:team" element={<ReviewTeamPage />} /></Routes>,
}
export const UserOverride: Story = { render: () => <TriggerRuleEditor scope="user" ruleKey="alice" /> }
export const Explanation: Story = { render: () => <TriggerExplanationDetails result={explanation} /> }

function EditablePathRules() {
  const [entries, setEntries] = useState(() => [
    pathEntryDraft({ match: ['docs/**', '*.md'], start: 'Off' }, 0),
    pathEntryDraft({ match: ['services/payments/'], owners: ['@acme/payments'], updates: 'Auto', updateDebounceSeconds: 30 }, 1),
  ])
  return <TriggerPathEditor entries={entries} onChange={setEntries} disabled={false} />
}

const instanceRule = { scope: 'Instance', key: 'default', source: 'database', revision: 7 }
const orgRule = { scope: 'Org', key: 'acme', source: 'database', revision: 4 }
const layer = (origin: TriggerRuleOrigin, settings: TriggerRuleSettings): TriggerRule => ({ origin, settings, deleted: false })
const instanceLayer = layer(instanceRule, { start: 'Command', reviewRequestTeams: ['acme/payments'] })
const orgLayer = layer(orgRule, { start: 'Auto', updates: 'Command', skipAuthors: ['renovate[bot]'] })
const teamLayer = layer(team, { start: 'Auto', updates: 'Auto', reviewRequestSource: 'manual', lockedFields: ['start'] })

/** A rule you can change and save: the story keeps it, with its history, until it is reloaded. */
function requestRule(scope: 'team' | 'repo', key: string, first: TriggerRuleSettings, inherited: object): Story {
  return {
    beforeEach: () => {
      const revision = (number: number, settings: TriggerRuleSettings): TriggerRule =>
        ({ origin: { scope, key, source: 'database', revision: number }, settings, updatedBy: 'alice', updatedAt: when, deleted: false })
      const saved = [revision(1, first)]
      const path = `/api/review-triggers/rules/${scope}/:key`
      const restore = stubApi({
        [`GET ${path}`]: () => saved[0],
        [`GET ${path}/inherited`]: { locks: {}, ...inherited },
        [`GET ${path}/revisions`]: () => saved,
        [`PUT ${path}`]: ({ body }) => {
          saved.unshift(revision(saved.length + 1, body as TriggerRuleSettings))
          return undefined
        },
        [`DELETE ${path}`]: () => {
          saved.unshift(revision(saved.length + 1, {}))
          return undefined
        },
        'GET /api/review-triggers/caps': [],
      })
      forceReviewApiMode('http')
      return () => {
        restore()
        forceReviewApiMode('fake')
      }
    },
    render: () => <StoryClient><TriggerRuleEditor scope={scope} ruleKey={key} /></StoryClient>,
  }
}

function StoryClient({ children }: { children: ReactNode }) {
  const [client] = useState(() => new QueryClient({ defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } } }))
  return <QueryClientProvider client={client}>{children}</QueryClientProvider>
}

/** GitHub #397: a team rule that ignores the requests GitHub makes from CODEOWNERS and locks Start. */
export const TeamRequestRule = requestRule('team', team.key, teamLayer.settings, {
  effective: { ...instanceLayer.settings, ...orgLayer.settings },
  provenance: { start: orgRule, updates: orgRule, skipAuthors: orgRule, reviewRequestTeams: instanceRule },
  contributions: [instanceLayer, orgLayer],
})
/** GitHub #397: a repo that takes itself out of the team's review requests. Its own Start does not count: the team locks it. */
export const RepoRequestRule = requestRule('repo', 'ledger', { start: 'Off', baseBranches: ['main'], reviewRequests: 'off' }, {
  effective: { ...instanceLayer.settings, ...orgLayer.settings, ...teamLayer.settings, lockedFields: undefined },
  provenance: { start: team, updates: team, skipAuthors: orgRule, reviewRequestTeams: instanceRule, reviewRequestSource: team },
  locks: { start: team },
  contributions: [instanceLayer, orgLayer, teamLayer],
})

export const FilesAndOwners: Story = { render: () => <EditablePathRules /> }
