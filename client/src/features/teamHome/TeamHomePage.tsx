import { Anchor, Badge, Button, Grid, Group, Paper, Stack, Text } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { TbLayoutDashboard } from 'react-icons/tb'
import { Link } from 'react-router'
import { useAgentTasks } from '../../api/agentTasks'
import { useCards } from '../../api/boards'
import { useMe } from '../../api/teamHome'
import { stateLabel } from '../board/boardVisuals'
import { MobileHomePage } from '../home/MobileHomePage'
import { formatRelativeAgo } from '../home/tasks/homeTasksModel'
import { MyChangesPane } from './MyChangesPane'
import { NeedsMePane } from './NeedsMePane'

const ACTIVE_TASK_STATES = new Set(['Queued', 'Dispatched', 'Working', 'Blocked'])

/**
 * GitHub #235: the team home at `/` (docs/features/017-team-home/design.md). Needs me first, then the signed-in person's
 * changes (GitHub #236: PRs they authored or their agents built) and own work in flight (cards and agent tasks they own). The
 * files cockpit moved to `/cockpit`, linked here and in the header. On a phone the three bands stay, with Needs me and My
 * changes first.
 */
export function TeamHomePage() {
  const isMobile = useMediaQuery('(max-width: 48em)') ?? false
  if (isMobile)
    return (
      <MobileHomePage
        needsMe={
          <Stack gap="md">
            <NeedsMePane />
            <MyChangesPane />
          </Stack>
        }
      />
    )
  return <TeamHomeDesktop />
}

function TeamHomeDesktop() {
  const me = useMe()
  return (
    <Stack gap="md" maw={1400} mx="auto" data-testid="team-home">
      <Group justify="space-between" wrap="wrap">
        <Stack gap={0}>
          <Text fw={700} size="xl">
            {me.data ? `Hi ${me.data.displayName ?? me.data.login}` : 'Home'}
          </Text>
          {me.data && (
            <Text size="xs" c="dimmed">
              {me.data.isBootstrapAdmin
                ? 'Signed in as the bootstrap admin: sign in with GitHub to act as yourself.'
                : me.data.teams.length > 0
                  ? `Teams: ${me.data.teams.filter((t) => !t.includes('/')).join(', ')}`
                  : 'No team yet'}
            </Text>
          )}
        </Stack>
        <Button component={Link} to="/cockpit" variant="default" size="xs" leftSection={<TbLayoutDashboard size={14} />}>
          Open cockpit
        </Button>
      </Group>
      <Grid gutter="md">
        <Grid.Col span={{ base: 12, md: 7 }}>
          <NeedsMePane />
        </Grid.Col>
        <Grid.Col span={{ base: 12, md: 5 }}>
          <Stack gap="md">
            <MyChangesPane />
            <MyWorkPane login={me.data?.login ?? null} />
          </Stack>
        </Grid.Col>
      </Grid>
    </Stack>
  )
}

const DAY_MS = 24 * 3600_000

/** The cards window: 30 days back, rounded down to midnight UTC so the query key stays the same all day. */
export function myWorkSince(now: number): string {
  return new Date(Math.floor((now - 30 * DAY_MS) / DAY_MS) * DAY_MS).toISOString()
}

/** The person's own cards (not done) and agent tasks (still running or waiting), newest first. */
export function MyWorkPane({ login, now = Date.now() }: { login: string | null; now?: number }) {
  const since = myWorkSince(now)
  const cards = useCards({ updatedSince: since }, login !== null)
  const tasks = useAgentTasks(false, { since: 'default' })
  const mine = (owner: string | null | undefined) => !!login && !!owner && owner.toLowerCase() === login.toLowerCase()
  const myCards = (cards.data?.cards ?? [])
    .filter((c) => mine(c.ownerLogin) && c.status !== 'Done' && c.status !== 'Canceled' && !c.archivedAt)
    .sort((a, b) => b.updatedAt.localeCompare(a.updatedAt))
    .slice(0, 12)
  const myTasks = (tasks.data?.items ?? [])
    .filter((t) => mine(t.ownerLogin) && ACTIVE_TASK_STATES.has(t.status))
    .slice(0, 12)

  return (
    <Stack gap="sm" data-testid="my-work-pane">
      <Text fw={700} size="lg">
        My work in flight
      </Text>
      <Paper withBorder radius="md" p="xs">
        <Text size="xs" c="dimmed" tt="uppercase" fw={700} mb={4}>
          Cards I own
        </Text>
        {myCards.length === 0 ? (
          <Text size="sm" c="dimmed">
            No open cards owned by you.
          </Text>
        ) : (
          <Stack gap={4}>
            {myCards.map((card) => (
              <Group key={card.id} gap={6} wrap="nowrap" justify="space-between">
                <Group gap={6} wrap="nowrap" style={{ minWidth: 0 }}>
                  <Text size="xs" c="dimmed" ff="monospace" style={{ flexShrink: 0 }}>
                    {card.identifier}
                  </Text>
                  <Anchor component={Link} to={`/boards/${card.boardId}?card=${card.id}`} size="sm" truncate>
                    {card.title}
                  </Anchor>
                </Group>
                <Badge size="xs" variant="light" color={card.status === 'NeedsDecision' ? 'orange' : 'gray'} style={{ flexShrink: 0 }}>
                  {stateLabel(card.status)}
                </Badge>
              </Group>
            ))}
          </Stack>
        )}
      </Paper>
      <Paper withBorder radius="md" p="xs">
        <Text size="xs" c="dimmed" tt="uppercase" fw={700} mb={4}>
          Agent tasks I started
        </Text>
        {myTasks.length === 0 ? (
          <Text size="sm" c="dimmed">
            No running agent tasks started by you.
          </Text>
        ) : (
          <Stack gap={4}>
            {myTasks.map((task) => (
              <Group key={task.id} gap={6} wrap="nowrap" justify="space-between">
                <Anchor component={Link} to={task.cardId ? `/thread/${task.cardId}` : `/orchestrator?task=${task.id}`} size="sm" truncate>
                  {task.title}
                </Anchor>
                <Group gap={4} wrap="nowrap" style={{ flexShrink: 0 }}>
                  <Badge size="xs" variant="light" color={task.status === 'Blocked' ? 'yellow' : 'active'}>
                    {task.status}
                  </Badge>
                  <Text size="xs" c="dimmed">
                    {formatRelativeAgo(task.createdAt, now)}
                  </Text>
                </Group>
              </Group>
            ))}
          </Stack>
        )}
      </Paper>
    </Stack>
  )
}
