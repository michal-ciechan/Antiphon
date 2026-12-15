import { Alert, Anchor, Badge, Button, Group, Loader, Paper, Select, Stack, Tabs, Text, Textarea, Title } from '@mantine/core'
import { useState } from 'react'
import { TbAlertTriangle, TbExternalLink, TbFileText, TbLayoutList, TbPhoto } from 'react-icons/tb'
import { Link, useSearchParams } from 'react-router'
import { getApiErrorMessage } from '../../api/client'
import {
  useArchitectureDecision,
  useChangeView,
  useSetChangeFlow,
  type ArchitectureReviewDto,
  type ChangeViewDto,
  type FlowStageDto,
} from '../../api/flows'
import { formatRelativeAgo } from '../home/tasks/homeTasksModel'
import { StageStrip } from './StageStrip'
import { ScreensPanel } from './ScreensPanel'
import { FLOW_SOURCE_LABEL, stageStateMeta } from './stageVisuals'
import { UserAvatar } from '../../shared/people/UserAvatar'

const CLASSIFIER = '__classifier__'

/**
 * GitHub #237: the change page (`/changes?repo=&pr=`, `?card=` or `?run=`): one change with its strip on top, how its flow was
 * picked (and a picker to override it), the architecture stage (approve or request changes when you may) and its reviews, and the
 * advisory UI stage. A card with a PR shows the PR's flow, so this page, the card and the review run show the same strip.
 * GitHub #238: a PR's page has a Screens tab (`&tab=screens`): before/after/diff screenshots of the stories it affects.
 */
export function ChangeViewerPage() {
  const [params] = useSearchParams()
  const pr = params.get('pr')
  const view = useChangeView({ repo: params.get('repo'), pr: pr ? Number(pr) : null, card: params.get('card'), run: params.get('run') })
  if (view.isLoading)
    return (
      <Group p="md">
        <Loader size="xs" />
        <Text size="sm" c="dimmed">
          Loading the change…
        </Text>
      </Group>
    )
  if (view.error || !view.data)
    return (
      <Alert color="red" title="Could not load the change" m="md">
        {getApiErrorMessage(view.error, 'Name a change: repo and pr, card, or run.')}
      </Alert>
    )
  return <ChangeView data={view.data} initialTab={params.get('tab')} />
}

export function ChangeView({ data, now: nowProp, initialTab }: { data: ChangeViewDto; now?: number; initialTab?: string | null }) {
  const [mountedAt] = useState(() => Date.now())
  const now = nowProp ?? mountedAt
  const hasScreens = !!data.repo && !!data.prNumber
  const [tab, setTab] = useState<string>(hasScreens && initialTab === 'screens' ? 'screens' : 'overview')
  return (
    <Stack gap="md" maw={1100} mx="auto" p="xs" data-testid="change-view">
      <Stack gap={2}>
        <Title order={3}>{data.title}</Title>
        <Group gap="xs" wrap="wrap">
          {data.repo && data.prNumber && (
            <Anchor href={data.url ?? undefined} target="_blank" rel="noreferrer" size="sm" ff="monospace">
              {data.repo}#{data.prNumber} <TbExternalLink size={11} />
            </Anchor>
          )}
          {data.runId && (
            <Anchor component={Link} to={`/reviews/${data.runId}`} size="sm">
              Review run
            </Anchor>
          )}
          {data.cardId && (
            <Anchor component={Link} to={`/thread/${data.cardId}`} size="sm">
              {data.cardIdentifier ?? 'Card'}
            </Anchor>
          )}
          {data.planPath && (
            <Anchor component={Link} to={`/plans?file=${encodeURIComponent(data.planPath)}`} size="sm">
              <Group gap={2} wrap="nowrap">
                <TbFileText size={12} />
                Plan
              </Group>
            </Anchor>
          )}
          {data.ownerLogin && <UserAvatar login={data.ownerLogin} size="md" />}
        </Group>
      </Stack>
      {data.strip ? (
        <Paper withBorder radius="md" p="sm">
          <StageStrip strip={data.strip} />
        </Paper>
      ) : (
        <Alert color="gray" title="No flow yet">
          A pull request gets its flow within a minute of its review starting.
        </Alert>
      )}
      {hasScreens ? (
        <Tabs value={tab} onChange={(v) => v && setTab(v)} keepMounted={false}>
          <Tabs.List mb="sm">
            <Tabs.Tab value="overview" leftSection={<TbLayoutList size={14} />}>
              Overview
            </Tabs.Tab>
            <Tabs.Tab value="screens" leftSection={<TbPhoto size={14} />}>
              Screens
            </Tabs.Tab>
          </Tabs.List>
          <Tabs.Panel value="overview">
            <Overview data={data} now={now} />
          </Tabs.Panel>
          <Tabs.Panel value="screens">
            <ScreensPanel repo={data.repo!} prNumber={data.prNumber!} />
          </Tabs.Panel>
        </Tabs>
      ) : (
        <Overview data={data} now={now} />
      )}
    </Stack>
  )
}

function Overview({ data, now }: { data: ChangeViewDto; now: number }) {
  return (
    <Stack gap="md">
      {data.flow && <FlowSection data={data} />}
      {data.strip && <ArchitectureSection data={data} now={now} />}
      {data.strip && <UiSection data={data} />}
    </Stack>
  )
}

function FlowSection({ data }: { data: ChangeViewDto }) {
  const flow = data.flow!
  const setFlow = useSetChangeFlow()
  const choose = (value: string | null) => {
    if (!value) return
    const next = value === CLASSIFIER ? null : value
    setFlow.mutate(data.prNumber ? { repo: data.repo, prNumber: data.prNumber, flow: next } : { cardId: data.cardId, flow: next })
  }
  return (
    <Paper withBorder radius="md" p="sm" data-testid="change-flow">
      <Stack gap={6}>
        <Group justify="space-between" wrap="wrap">
          <Group gap={6}>
            <Text fw={700}>Flow {flow.flow}</Text>
            <Badge size="sm" variant="light" color="gray" tt="none">
              {flow.layer} · {flow.location} · {flow.revision}
            </Badge>
          </Group>
          <Select
            size="xs"
            w={220}
            aria-label="Change the flow"
            value={flow.flow}
            onChange={choose}
            disabled={setFlow.isPending}
            data={[...flow.flows.map((f) => ({ value: f, label: f })), { value: CLASSIFIER, label: 'Let the classifier pick' }]}
          />
        </Group>
        <Text size="sm">
          Picked by <b>{FLOW_SOURCE_LABEL[flow.source] ?? flow.source}</b>: {flow.reason}
        </Text>
        {flow.unsure && (
          <Alert color="yellow" p="xs" icon={<TbAlertTriangle size={14} />}>
            The classifier was unsure, so this change follows the default flow. Pick another above, add a <code>flow:&lt;name&gt;</code> label,
            or comment <code>/antiphon flow &lt;name&gt;</code> on the PR.
          </Alert>
        )}
        {flow.problems.length > 0 && (
          <Alert color="red" p="xs" title="Flow file problems" data-testid="change-flow-problems">
            <Stack gap={2}>
              {flow.problems.map((p) => (
                <Text key={p} size="xs" ff="monospace">
                  {p}
                </Text>
              ))}
            </Stack>
          </Alert>
        )}
        {setFlow.error && (
          <Text size="xs" c="red">
            {getApiErrorMessage(setFlow.error, 'The flow could not be changed.')}
          </Text>
        )}
      </Stack>
    </Paper>
  )
}

function ArchitectureSection({ data, now }: { data: ChangeViewDto; now: number }) {
  const gate = data.architectureGate
  const decide = useArchitectureDecision()
  const [note, setNote] = useState('')
  if (!gate && data.architecture.length === 0) return null
  const target = { repo: data.repo, prNumber: data.prNumber, cardId: data.cardId, stageId: gate?.stageId ?? null }
  const approvers = gate ? [...gate.approverUsers.map((u) => `@${u}`), ...gate.approverTeams.map((t) => `team ${t}`)] : []
  return (
    <Paper withBorder radius="md" p="sm" data-testid="change-architecture">
      <Stack gap={6}>
        <Group gap={6}>
          <Text fw={700}>Architecture</Text>
          {gate && (
            <Badge size="sm" color={stageStateMeta(gate.state).color} variant="light">
              {stageStateMeta(gate.state).label}
            </Badge>
          )}
        </Group>
        {gate && (
          <Text size="sm">
            {gate.requirePerson
              ? `A person approves (${gate.why})${approvers.length > 0 ? `: ${approvers.join(', ')}` : ''}.`
              : `No person is required (${gate.why}); a recorded agent review lets the change proceed.`}
          </Text>
        )}
        {gate?.viewerCanApprove && gate.state !== 'skipped' && (
          <Stack gap={4}>
            <Textarea
              size="xs"
              autosize
              minRows={1}
              placeholder="Note (required to request changes)"
              value={note}
              onChange={(e) => setNote(e.currentTarget.value)}
              aria-label="Architecture note"
            />
            <Group gap="xs">
              <Button
                size="xs"
                color="teal"
                loading={decide.isPending}
                onClick={() => decide.mutate({ ...target, decision: 'approved', note: note || null }, { onSuccess: () => setNote('') })}
              >
                Approve architecture
              </Button>
              <Button
                size="xs"
                variant="default"
                disabled={note.trim().length === 0}
                loading={decide.isPending}
                onClick={() => decide.mutate({ ...target, decision: 'changes-requested', note }, { onSuccess: () => setNote('') })}
              >
                Request changes
              </Button>
            </Group>
            {decide.error && (
              <Text size="xs" c="red">
                {getApiErrorMessage(decide.error, 'The decision was not recorded.')}
              </Text>
            )}
          </Stack>
        )}
        {data.architecture.map((review) => (
          <ReviewLine key={review.id} review={review} now={now} />
        ))}
      </Stack>
    </Paper>
  )
}

function ReviewLine({ review, now }: { review: ArchitectureReviewDto; now: number }) {
  const who = review.reviewer === 'person' ? `@${review.actor}` : review.reviewer === 'agent' ? review.actor : 'Rule'
  return (
    <Group gap={6} wrap="nowrap" align="flex-start" data-testid="architecture-review">
      <Badge size="xs" color={review.decision === 'approved' ? 'teal' : 'orange'} variant="light" style={{ flexShrink: 0 }}>
        {review.stageId} · {review.decision}
      </Badge>
      <Text size="xs">
        {who}
        {review.planRevision ? ` at plan ${review.planRevision.slice(0, 10)}` : ''} · {formatRelativeAgo(review.createdAt, now)}
        {review.summary ? `: ${review.summary}` : ''}
      </Text>
    </Group>
  )
}

/** D7: the UI stage is advisory: a person can record that they looked, or suggest changes, and neither blocks the merge. */
function UiSection({ data }: { data: ChangeViewDto }) {
  const decide = useArchitectureDecision()
  const [note, setNote] = useState('')
  const ui: FlowStageDto | undefined = data.strip?.stages.find((s) => s.review === 'ui' && s.state !== 'skipped')
  if (!ui) return null
  const target = { repo: data.repo, prNumber: data.prNumber, cardId: data.cardId, stageId: ui.id }
  return (
    <Paper withBorder radius="md" p="sm" data-testid="change-ui">
      <Stack gap={6}>
        <Group gap={6}>
          <Text fw={700}>{ui.label}</Text>
          <Badge size="sm" variant="light" color="cyan">
            Advisory
          </Badge>
        </Group>
        <Text size="sm" c="dimmed">
          {ui.detail ?? 'Advisory: never blocks the merge.'}
        </Text>
        <Group gap="xs" align="flex-end">
          <Textarea size="xs" autosize minRows={1} w={320} placeholder="Suggestion" value={note} onChange={(e) => setNote(e.currentTarget.value)} aria-label="UI note" />
          <Button size="xs" variant="default" loading={decide.isPending} onClick={() => decide.mutate({ ...target, decision: 'approved', note: note || null })}>
            Looked at it
          </Button>
          <Button
            size="xs"
            variant="default"
            disabled={note.trim().length === 0}
            loading={decide.isPending}
            onClick={() => decide.mutate({ ...target, decision: 'changes-requested', note })}
          >
            Suggest changes
          </Button>
        </Group>
      </Stack>
    </Paper>
  )
}
