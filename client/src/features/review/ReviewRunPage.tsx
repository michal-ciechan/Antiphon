import { UserAvatar } from '../../shared/people/UserAvatar'
import { Anchor, Badge, Button, Group, Paper, Skeleton, Stack, Tabs, Text, Tooltip } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useState } from 'react'
import { TbAdjustments, TbArrowLeft, TbFileSearch, TbFileText, TbGitPullRequest, TbHierarchy3, TbListTree, TbPresentation, TbSparkles,
  TbTimeline } from 'react-icons/tb'
import { Link, useParams, useSearchParams } from 'react-router'
import { ApiError, getApiErrorMessage } from '../../api/client'
import { useSuggestion } from '../../shared/suggestions'
import { useByoaPageContext } from '../byoa/byoaContext'
import { reviewRunContribution } from '../byoa/pageContexts'
import { FakeApiBanner } from './components/FakeApiBanner'
import { GateKindBadge } from './components/ReviewBadges'
import { QueryErrorAlert } from './components/ReviewProblem'
import { nonBlockingText } from './runs/openCounts'
import { useReviewLiveUpdates } from './reviewApi'
import { FindingsTab } from './run/findings/FindingsTab'
import { CloseRunModal } from './run/CloseRunModal'
import { openGate, viewerBlockReason } from './run/gateRules'
import { RequestRoundModal } from './run/RequestRoundModal'
import { openHumanGate } from './run/runPause'
import { RunTriggerDetails } from './triggers/RunTriggerDetails'
import { RunHeader } from './run/RunHeader'
import { RunActivity } from './components/RunActivity'
import { RunChangePanel } from '../teamHome/RunChangePanel'
import { ConfigTab } from './run/ConfigTab'
import { LookupsTab } from './run/LookupsTab'
import { SummaryLayoutTab } from './run/SummaryLayoutTab'
import { DeckTab } from './deck/DeckTab'
import { displayedRunStatus } from './reviewMeta'
import { RunLivePanel } from './run/next/RunLivePanel'
import { RunTabBar } from './run/next/RunTabBar'
import { SinceTab } from './run/next/SinceTab'
import { TimelineTab } from './run/TimelineTab'
import { TraceTab } from './run/trace/TraceTab'
import { WorkflowTab } from './run/workflow/WorkflowTab'
import { useNow } from './useNow'
import { useRefreshReviewRun, useReviewFindings, useReviewMe, useReviewRun } from './useReview'

const TABS = ['findings', 'workflow', 'timeline', 'trace', 'deck', 'lookups', 'summary', 'config'] as const
type Tab = (typeof TABS)[number] | 'since'

const PULSE_CSS = '@keyframes reviewPulse { 0%, 100% { box-shadow: 0 0 0 0 rgba(59,123,245,0.55); } 50% { box-shadow: 0 0 0 5px rgba(59,123,245,0); } }'

/** GitHub #70: the guide for writing checks or importing an external review prompt or skill. */
export const CHECKS_GUIDE_URL =
  'https://github.com/michal-ciechan/Antiphon/blob/master/docs/features/012-review-engine/getting-started.md#importing-an-external-review-prompt-or-skill-github-70'

function ChecksGuideLink() {
  return (
    <Group justify="flex-end" mt="sm">
      <Anchor href={CHECKS_GUIDE_URL} target="_blank" rel="noreferrer" size="xs" c="dimmed" data-testid="review-checks-guide">
        How to write review checks, or import a review prompt or skill
      </Anchor>
    </Group>
  )
}

function RunSkeleton() {
  return (
    <Stack gap="sm" p="md">
      <Skeleton h={12} w={110} />
      <Group justify="space-between" align="flex-start" wrap="wrap">
        <Stack gap={8} style={{ flex: 1, minWidth: 260 }}>
          <Skeleton h={14} w={220} />
          <Skeleton h={26} w="70%" />
          <Skeleton h={12} w="50%" />
        </Stack>
        <Skeleton h={64} w={420} radius="md" />
      </Group>
      <Skeleton h={34} radius="sm" />
      <Skeleton h={360} radius="md" />
    </Stack>
  )
}

/**
 * /reviews/:runId — one run: header, gate, and the Findings / Workflow / Timeline / Trace / Deck (GitHub #217) / Lookups / Summary (GitHub #278) / Effective config tabs (?tab=; GitHub #178:
 * ?tab=policy opens the Effective config tab on its Policy section). `?finding=<key>`
 * opens the Findings tab on that finding (the link in each inline comment and thread reply, GH-59). The
 * viewer is `GET /api/review-me`; what they may decide comes from each gate's `viewerCanDecide`.
 */
export function ReviewRunPage() {
  useReviewLiveUpdates()
  const { runId } = useParams<{ runId: string }>()
  const [params, setParams] = useSearchParams()
  // GitHub #178: the Policy tab (GitHub #160) is now the Policy section of the Effective config tab.
  const legacyPolicy = params.get('tab') === 'policy'
  // Waiting for approval (src/stories/suggestions); each is off in the app.
  const nextHeader = useSuggestion('run-header')
  const nextTabs = useSuggestion('run-tabs')
  const nextLive = useSuggestion('run-live')
  const since = useSuggestion('run-since')
  // A link to one finding still opens it.
  const home: Tab = since && !params.get('finding') ? 'since' : 'findings'
  const tab: Tab = legacyPolicy ? 'config' : (TABS.find((t) => t === params.get('tab')) ?? home)
  const now = useNow()
  const me = useReviewMe()
  const run = useReviewRun(runId)
  const findings = useReviewFindings(runId)
  const refresh = useRefreshReviewRun(runId ?? '')
  const [roundRequest, setRoundRequest] = useState<{ runId: string; gateId?: string } | null>(null)
  const [closeOpen, setCloseOpen] = useState(false)
  const requestRefresh = () =>
    refresh.mutate(undefined, {
      onSuccess: () => notifications.show({ color: 'gray', message: 'Sync requested: Antiphon re-reads the change from the code host.' }),
    })
  const setTab = (t: string | null) =>
    setParams(
      (p) => {
        if (!t || t === (since ? 'since' : 'findings')) p.delete('tab')
        else p.set('tab', t)
        if (since && t === 'since') p.delete('finding')
        return p
      },
      { replace: true },
    )

  // GitHub #113: what this page shows, for the header's BYOA drawer. The findings and workflow tabs add their selection.
  const byoaErrors = [run.error, findings.error, me.error].filter((e) => !!e).map((e) => getApiErrorMessage(e, 'An error is shown on the page.'))
  useByoaPageContext(
    run.data
      ? reviewRunContribution(run.data, findings.data?.items ?? [], tab, byoaErrors)
      : runId
        ? { area: 'reviews', title: 'Review run', route: '/reviews/:runId', guide: 'reviews', tab, ids: { runId }, errors: byoaErrors, apiRoutes: [{ method: 'GET', path: `/api/review-runs/${runId}`, description: 'the run', scope: 'reviews.read' }] }
        : null,
  )

  if (run.isLoading || me.isLoading) return <RunSkeleton />
  if (!run.data) {
    const missing = run.error instanceof ApiError && run.error.status === 404
    return (
      <Stack gap="sm" p="md">
        <FakeApiBanner />
        <Anchor component={Link} to="/reviews" size="xs" c="dimmed">
          <Group gap={4}>
            <TbArrowLeft size={12} /> Review runs
          </Group>
        </Anchor>
        <QueryErrorAlert
          title={missing ? 'No such review run' : 'Could not load the run'}
          error={run.error}
          onRetry={missing ? undefined : () => void run.refetch()}
          retrying={run.isFetching}
        />
      </Stack>
    )
  }

  const r = run.data
  const gate = openGate(r)
  const working = displayedRunStatus(r) === 'Running'
  const items = findings.data?.items ?? []
  const open = items.filter((f) => f.status === 'Open' || f.status === 'Disputed' || f.status === 'WillFix').length
  // GitHub #267: open findings that do not block (below the bar, or worth advice) are named apart, so "2" is not read as 2 problems.
  const nonBlocking = nonBlockingText(r)
  const openBadge = (
    <Badge size="xs" variant="light" color={r.openBlockers > 0 ? 'danger' : 'gray'} data-testid="review-run-open-badge">
      {open}
    </Badge>
  )

  return (
    <Stack gap="sm" p="md">
      <FakeApiBanner />
      {run.error && <QueryErrorAlert title="Could not refresh the run; showing the last copy" error={run.error} onRetry={() => void run.refetch()} retrying={run.isFetching} />}
      <RunHeader run={r} now={now} onRefresh={requestRefresh} refreshing={refresh.isPending}
        onRequestRound={() => setRoundRequest({ runId: r.id, gateId: openHumanGate(r.gates)?.id })} onCloseRun={() => setCloseOpen(true)} />
      {!nextHeader && <RunTriggerDetails run={r} />}
      {working && nextLive ? <RunLivePanel run={r} onStop={() => setCloseOpen(true)} /> : !nextHeader && <RunActivity run={r} now={now} />}
      <RunChangePanel runId={r.id} now={now} />
      <RequestRoundModal runId={r.id} opened={roundRequest?.runId === r.id} gateId={roundRequest?.gateId} onClose={() => setRoundRequest(null)} />
      <CloseRunModal runId={r.id} opened={closeOpen} onClose={() => setCloseOpen(false)} />
      {gate && tab !== 'findings' && !nextHeader && (
        <Paper withBorder p={6} radius="md" style={{ borderLeft: '3px solid var(--mantine-color-pink-6)' }}>
          <Group justify="space-between" wrap="wrap" gap="xs">
            <Group gap={6} wrap="wrap">
              <GateKindBadge kind={gate.kind} />
              <Text size="xs">
                open ·{' '}
                {gate.assigneeLogin ? (
                  <>
                    assigned to <UserAvatar login={gate.assigneeLogin} displayName={gate.assigneeDisplayName} size="xs" room="wide" />
                  </>
                ) : (
                  `unassigned in ${gate.teamKey ?? 'the team queue'}`
                )}
              </Text>
              <Text size="xs" c="dimmed">
                {viewerBlockReason(gate) ?? 'You can decide it.'}
              </Text>
            </Group>
            <Button size="compact-xs" variant="light" color="pink" onClick={() => setTab('findings')}>
              Open the gate panel
            </Button>
          </Group>
        </Paper>
      )}
      <Tabs value={tab} onChange={setTab} keepMounted>
        {nextTabs ? <RunTabBar view={tab} onChange={setTab} open={open} blockers={r.openBlockers > 0} withSince={since} /> : <Tabs.List>
          {since && <Tabs.Tab value="since" leftSection={<TbSparkles size={14} />}>Since you were here</Tabs.Tab>}
          <Tabs.Tab value="findings" leftSection={<TbGitPullRequest size={14} />} rightSection={nonBlocking ? <Tooltip label={`${open} open, of which ${nonBlocking}: these do not block`}>{openBadge}</Tooltip> : openBadge}>
            Findings
          </Tabs.Tab>
          <Tabs.Tab value="workflow" leftSection={<TbHierarchy3 size={14} />}>
            Workflow
          </Tabs.Tab>
          <Tabs.Tab value="timeline" leftSection={<TbTimeline size={14} />}>
            Timeline
          </Tabs.Tab>
          <Tabs.Tab value="trace" leftSection={<TbListTree size={14} />}>
            Trace
          </Tabs.Tab>
          <Tabs.Tab value="deck" leftSection={<TbPresentation size={14} />}>
            Deck
          </Tabs.Tab>
          <Tabs.Tab value="lookups" leftSection={<TbFileSearch size={14} />}>
            Lookups
          </Tabs.Tab>
          <Tabs.Tab value="summary" leftSection={<TbFileText size={14} />}>
            Summary
          </Tabs.Tab>
          <Tabs.Tab value="config" leftSection={<TbAdjustments size={14} />}>
            Effective config
          </Tabs.Tab>
        </Tabs.List>}
        {since && (
          <Tabs.Panel value="since" pt="sm">
            {tab === 'since' && <SinceTab run={r} findings={items} now={now} viewerLogin={me.data?.login ?? null} />}
          </Tabs.Panel>
        )}
        <Tabs.Panel value="findings" pt="sm">
          {findings.error && !findings.data ? (
            <QueryErrorAlert title="Could not load findings" error={findings.error} onRetry={() => void findings.refetch()} retrying={findings.isFetching} />
          ) : !me.data ? (
            <QueryErrorAlert
              title="Could not tell who you are"
              error={me.error}
              fallback="GET /api/review-me did not answer, so replies and gate decisions are unavailable."
              onRetry={() => void me.refetch()}
              retrying={me.isFetching}
            />
          ) : findings.isLoading ? (
            <Stack gap={6}>
              {[0, 1, 2].map((i) => (
                <Skeleton key={i} h={56} radius="sm" />
              ))}
            </Stack>
          ) : (
            <FindingsTab key={r.id} run={r} findings={items} viewer={me.data} now={now} initialFindingKey={params.get('finding')} />
          )}
          <ChecksGuideLink />
        </Tabs.Panel>
        <Tabs.Panel value="workflow" pt="sm">
          {/* rendered only while visible: React Flow measures its container */}
          {tab === 'workflow' && <WorkflowTab run={r} now={now} />}
          <ChecksGuideLink />
        </Tabs.Panel>
        <Tabs.Panel value="timeline" pt="sm">
          {tab === 'timeline' && <TimelineTab run={r} now={now} />}
        </Tabs.Panel>
        <Tabs.Panel value="trace" pt="sm">
          {/* GitHub #124: fetched only while visible; a sessions trace can be large */}
          {tab === 'trace' && <TraceTab run={r} />}
        </Tabs.Panel>
        <Tabs.Panel value="deck" pt="sm">
          {tab === 'deck' && <DeckTab runId={r.id} iteration={r.iterations.at(-1)?.iteration} />}
        </Tabs.Panel>
        <Tabs.Panel value="lookups" pt="sm">
          {/* GitHub #274: what the reviewers looked up beyond their packs, per group, with repeats across groups */}
          {tab === 'lookups' && <LookupsTab runId={r.id} coverage={r.diffCoverage} />}
        </Tabs.Panel>
        <Tabs.Panel value="summary" pt="sm">
          {/* GitHub #278 follow-up: this run's summary, approval or gate comment in a summary layout (the viewer's own, for the preview only) */}
          {tab === 'summary' && <SummaryLayoutTab runId={r.id} />}
        </Tabs.Panel>
        <Tabs.Panel value="config" pt="sm">
          {/* GitHub #178: the effective configuration of every kind, each value with the layer that set it (#160's policy is one section) */}
          {tab === 'config' && <ConfigTab run={r} initialSection={legacyPolicy ? 'policy' : undefined} />}
        </Tabs.Panel>
      </Tabs>
      <style>{PULSE_CSS}</style>
    </Stack>
  )
}
