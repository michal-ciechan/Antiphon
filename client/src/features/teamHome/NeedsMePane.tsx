import { UserAvatar } from '../../shared/people/UserAvatar'
import { useState } from 'react'
import {
  Alert, Anchor, Badge, Button, Collapse, Group, Loader, Paper, SegmentedControl, Stack, Text, TextInput, Tooltip, UnstyledButton,
} from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { TbChevronDown, TbChevronRight, TbCircleCheck, TbExternalLink } from 'react-icons/tb'
import { Link, useNavigate } from 'react-router'
import { getApiErrorMessage } from '../../api/client'
import {
  useNeedsMe, useRunNeedsMeAction, type NeedsMeActionDto, type NeedsMeDto, type NeedsMeItemDto, type NeedsMeLens,
} from '../../api/teamHome'
import { AttentionRow } from '../attention/AttentionPanel'
import { formatRelativeAgo } from '../home/tasks/homeTasksModel'
import { partitionFleet } from '../attention/attentionVisuals'
import { StandingRecoveryList } from '../attention/StandingRecoveryList'
import { useSuggestion } from '../../shared/suggestions'
import { NeedsYouList } from './NeedsYouList'
import { AUDIENCE_LABEL, KIND_META, LENS_STORAGE_KEY } from './needsMeVisuals'
import { PushToggle } from './PushToggle'

function storedLens(): NeedsMeLens {
  try {
    const value = window.localStorage.getItem(LENS_STORAGE_KEY)
    return value === 'team' || value === 'everyone' ? value : 'me'
  } catch {
    return 'me'
  }
}

/**
 * GitHub #235: Needs me, the team home's first pane: everything waiting on the signed-in person (review gates, asks,
 * NeedsDecision cards, blocked agent questions), each with its primary action inline, plus a Me / My team / Everyone lens.
 * Operators also see a Fleet group with Attention's rows and actions.
 */
export function NeedsMePane({ now }: { now: number }) {
  return useSuggestion('needs-you') ? <NeedsYouList now={now} /> : <NeedsMePaneToday now={now} />
}

function NeedsMePaneToday({ now }: { now: number }) {
  const [lens, setLens] = useState<NeedsMeLens>(storedLens)
  const needs = useNeedsMe(lens)
  const choose = (value: string) => {
    const next = value as NeedsMeLens
    setLens(next)
    try {
      window.localStorage.setItem(LENS_STORAGE_KEY, next)
    } catch {
      // Storage blocked: the lens still applies for this visit.
    }
  }

  return (
    <Stack gap="sm" data-testid="needs-me-pane">
      <Group justify="space-between" wrap="wrap" gap="xs">
        <Group gap="xs">
          <Text fw={700} size="lg">
            Needs me
          </Text>
          {needs.data && (
            <Badge size="sm" variant={needs.data.count > 0 ? 'filled' : 'light'} color={needs.data.count > 0 ? 'danger' : 'gray'}>
              {needs.data.count}
            </Badge>
          )}
        </Group>
        <Group gap="xs" wrap="wrap">
          <PushToggle />
          <SegmentedControl
            size="xs"
            value={lens}
            onChange={choose}
            data={[
              { value: 'me', label: 'Me' },
              { value: 'team', label: 'My team' },
              { value: 'everyone', label: 'Everyone' },
            ]}
            aria-label="Whose items to show"
          />
        </Group>
      </Group>
      {needs.isLoading && (
        <Group justify="center" py="lg">
          <Loader size="sm" />
        </Group>
      )}
      {needs.error && (
        <Alert color="danger" title="Could not load what needs you">
          {getApiErrorMessage(needs.error, 'No response from the server.')}
        </Alert>
      )}
      {needs.data && <NeedsMeList data={needs.data} now={now} />}
    </Stack>
  )
}

export function NeedsMeList({ data, now }: { data: NeedsMeDto; now: number }) {
  const { recovery, remaining } = partitionFleet(data.fleet)
  return (
    <Stack gap="xs">
      <StandingRecoveryList items={recovery} />
      {data.items.length === 0 ? (
        <Paper withBorder radius="md" p="md">
          <Group gap="xs" wrap="nowrap" align="flex-start">
            <TbCircleCheck size={18} color="var(--mantine-color-green-5)" style={{ flexShrink: 0 }} />
            <Stack gap={2}>
              <Text size="sm" c="dimmed">
                {data.lens === 'me' ? 'Nothing needs you right now.' : 'Nothing is waiting here.'}
              </Text>
              {/* GitHub #241: say what will show up, for someone new */}
              <Text size="xs" c="dimmed" data-testid="needs-me-empty-help">
                Reviews of your pull requests, architecture approvals, questions from agents, decisions on your cards, promotions and
                rollbacks show up here.{' '}
                <Anchor component={Link} to="/guides/get-started" size="xs">
                  Get started
                </Anchor>
              </Text>
            </Stack>
          </Group>
        </Paper>
      ) : (
        data.items.map((item) => <NeedsMeRow key={item.id} item={item} now={now} />)
      )}
      <FleetGroup items={remaining} />
    </Stack>
  )
}

function FleetGroup({ items }: { items: NonNullable<NeedsMeDto['fleet']> }) {
  const [open, setOpen] = useState(false)
  const navigate = useNavigate()
  if (items.length === 0) return null
  return (
    <Paper withBorder radius="md" p="xs" data-testid="needs-me-fleet">
      <UnstyledButton onClick={() => setOpen((o) => !o)} w="100%">
        <Group gap="xs">
          {open ? <TbChevronDown size={14} /> : <TbChevronRight size={14} />}
          <Text size="sm" fw={600}>
            Fleet
          </Text>
          <Badge size="xs" variant="light" color="gray">
            {items.length}
          </Badge>
          <Text size="xs" c="dimmed">
            operator view: agents, runners and queues that need a hand
          </Text>
        </Group>
      </UnstyledButton>
      <Collapse in={open}>
        <Stack gap={6} mt="xs">
          {open && items.map((item, i) => (
            <AttentionRow key={`${item.kind}-${item.taskId ?? item.cardId ?? item.messageId ?? i}`} item={item} onOpen={(target) => navigate(target)} />
          ))}
        </Stack>
      </Collapse>
    </Paper>
  )
}

export function NeedsMeRow({ item, now }: { item: NeedsMeItemDto; now: number }) {
  const meta = KIND_META[item.kind] ?? KIND_META.Code
  const audience = AUDIENCE_LABEL[item.audience]
  const inline = item.actions.filter((a) => a.method !== null)
  return (
    <Paper
      withBorder
      radius="md"
      p="xs"
      data-testid={`needs-me-item-${item.id}`}
      style={{ borderLeft: `3px solid var(--mantine-color-${meta.color}-5)` }}
    >
      <Stack gap={4}>
        <Group gap={6} wrap="wrap" justify="space-between" align="flex-start">
          <Group gap={6} wrap="wrap" style={{ minWidth: 0, flex: '1 1 260px' }}>
            <Badge size="xs" variant="light" color={meta.color}>
              {meta.label}
            </Badge>
            {item.slaState && item.slaState !== 'Ok' && (
              <Badge size="xs" variant="filled" color={item.slaState === 'Breached' ? 'danger' : 'warning'}>
                {item.slaState === 'Breached' ? 'SLA breached' : 'due soon'}
              </Badge>
            )}
            {audience && (
              <Badge size="xs" variant="outline" color="gray">
                {audience}
              </Badge>
            )}
            <Anchor component={Link} to={item.link} fw={600} size="sm" style={{ minWidth: 0 }}>
              {item.title}
            </Anchor>
          </Group>
          <Text size="xs" c="dimmed" style={{ whiteSpace: 'nowrap' }}>
            {formatRelativeAgo(item.since, now)}
          </Text>
        </Group>
        {(item.repo || item.team || item.owner) && (
          <Text size="xs" c="dimmed" ff="monospace">
            {[item.repo, item.team && `team ${item.team}`].filter(Boolean).join(' · ')}
            {item.owner && (
              <>
                {item.repo || item.team ? ' · ' : ''}
                <UserAvatar login={item.owner} size="xs" />
              </>
            )}
          </Text>
        )}
        {item.detail && (
          <Text size="xs" c="dimmed" lineClamp={2}>
            {item.detail}
          </Text>
        )}
        <Group gap={6} wrap="wrap" mt={2}>
          {inline.map((action) => (
            <ActionControl key={action.kind + action.url} action={action} primary={action === item.primaryAction || action.kind === item.primaryAction.kind} />
          ))}
          <Button component={Link} to={item.link} size="compact-xs" variant="subtle" rightSection={<TbExternalLink size={12} />}>
            Open
          </Button>
        </Group>
      </Stack>
    </Paper>
  )
}

/** One inline action: a button, choice buttons, or a text answer with Send. */
function ActionControl({ action, primary }: { action: NeedsMeActionDto; primary: boolean }) {
  const run = useRunNeedsMeAction()
  const [text, setText] = useState('')
  const [pendingChoice, setPendingChoice] = useState<string | null>(null)
  const submit = (choice?: string) =>
    run.mutate(
      { action, text, choice },
      {
        onSuccess: () => {
          notifications.show({ color: 'green', message: `${action.label}: done` })
          setText('')
          setPendingChoice(null)
        },
        onError: (error) => notifications.show({ color: 'red', message: getApiErrorMessage(error, `${action.label} failed`) }),
      },
    )

  const choices = action.choices ?? []
  if (choices.length > 0) {
    const chosen = choices.find((c) => c.id === pendingChoice)
    return (
      <Group gap={4} wrap="wrap">
        {choices.map((choice) => (
          <Button
            key={choice.id}
            size="compact-xs"
            variant={pendingChoice === choice.id ? 'filled' : 'light'}
            loading={run.isPending && pendingChoice === choice.id}
            onClick={() => (choice.needsText ? setPendingChoice(choice.id) : (setPendingChoice(choice.id), submit(choice.id)))}
          >
            {choice.label}
          </Button>
        ))}
        {chosen?.needsText && (
          <>
            <TextInput size="xs" placeholder="Reason" value={text} onChange={(e) => setText(e.currentTarget.value)} style={{ flex: '1 1 160px', minWidth: 0, maxWidth: 260 }} />
            <Button size="compact-xs" disabled={text.trim().length === 0} loading={run.isPending} onClick={() => submit(chosen.id)}>
              Send
            </Button>
          </>
        )}
      </Group>
    )
  }

  if (action.needsText) {
    return (
      <Group gap={4} wrap="nowrap" style={{ flex: '1 1 240px', minWidth: 0, maxWidth: 420 }}>
        <TextInput
          size="xs"
          style={{ flex: 1, minWidth: 0 }}
          placeholder={action.kind === 'decide-card' ? 'What was decided?' : 'Your answer'}
          value={text}
          onChange={(e) => setText(e.currentTarget.value)}
          onKeyDown={(e) => {
            if (e.key === 'Enter' && text.trim().length > 0) submit()
          }}
          aria-label={action.label}
        />
        <Button size="compact-xs" disabled={text.trim().length === 0} loading={run.isPending} onClick={() => submit()}>
          {action.label}
        </Button>
      </Group>
    )
  }

  return (
    <Tooltip label={action.kind === 'approve-gate' ? 'Approve at the reviewed head' : action.label} withArrow openDelay={400}>
      <Button size="compact-xs" variant={primary ? 'filled' : 'default'} loading={run.isPending} onClick={() => submit()}>
        {action.label}
      </Button>
    </Tooltip>
  )
}
