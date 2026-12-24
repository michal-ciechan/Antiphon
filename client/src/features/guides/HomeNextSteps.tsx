import { Alert, Anchor, Button, CloseButton, Group, Paper, Stack, Text } from '@mantine/core'
import { TbBook, TbCircle, TbCircleCheck, TbRoute } from 'react-icons/tb'
import { Link } from 'react-router'
import { useGuides, useGuideSetup, useSetGuideSetupDismissed } from '../../api/guides'

/**
 * GitHub #241: what to do next, on the home page, for someone new. With no repo followed: Add a repo. For a sign-in that reaches only
 * reviews: Get started and the guides. Nothing when Antiphon already follows repos (the built-in flow hint is on the Team flow pane).
 */
export function HomeNextSteps() {
  const guides = useGuides()
  const data = guides.data
  if (!data) return null
  const yours = data.yourRepos ?? []
  if (!data.canSeeRepos)
    return (
      <Alert color="blue" variant="light" icon={<TbBook size={18} />} title="New to Antiphon?" data-testid="home-next-steps">
        <Text size="sm">
          Needs you below lists what waits on you: reviews of your pull requests and anything a teammate or an agent asked you. To set
          Antiphon up for your repo, start with the guides.
        </Text>
        {yours.length > 0 && (
          <Text size="sm" mt={4} data-testid="home-your-repos">
            You can push to {yours.slice(0, 3).map((r) => r.repo).join(', ')}
            {yours.length > 3 ? ` and ${yours.length - 3} more` : ''}: pick one in a guide's repo box and its copy prompt carries what
            Antiphon knows about it.
          </Text>
        )}
        <Group gap="xs" mt="xs">
          <Button component={Link} to="/guides/get-started" size="xs">
            Get started
          </Button>
          <Button component={Link} to="/guides/add-a-repo" size="xs" variant="default">
            Add a repo
          </Button>
          <Button component={Link} to="/guides" size="xs" variant="subtle">
            All guides
          </Button>
        </Group>
      </Alert>
    )
  if (data.repos.length > 0) return null
  return (
    <Alert color="blue" variant="light" icon={<TbBook size={18} />} title="Antiphon is not following any repo yet" data-testid="home-next-steps">
      <Text size="sm">
        Add a repo and its pull requests are reviewed, each change shows its stages here, and what waits on you lands in Needs you.
      </Text>
      <Group gap="xs" mt="xs">
        <Button component={Link} to="/guides/add-a-repo" size="xs">
          Add a repo
        </Button>
        <Button component={Link} to="/guides/get-started" size="xs" variant="default">
          Get started
        </Button>
        <Button component={Link} to="/guides" size="xs" variant="subtle">
          All guides
        </Button>
      </Group>
    </Alert>
  )
}

/**
 * GitHub #244: the first-day Set up checklist on the home page: a repo followed, its own flows, notifications on, a BYOA key made. Each
 * item ticks itself from what Antiphon already knows (`GET /api/guides/setup`) and links its guide. It hides once every item is done,
 * or when the person dismisses it (kept per person, on the server).
 */
export function HomeSetupChecklist() {
  const setup = useGuideSetup()
  const dismiss = useSetGuideSetupDismissed()
  const data = setup.data
  if (!data || data.dismissed || data.items.every((i) => i.done)) return null
  const done = data.items.filter((i) => i.done).length
  return (
    <Paper withBorder radius="md" p="sm" data-testid="setup-checklist">
      <Group justify="space-between" align="flex-start" wrap="nowrap" gap="xs">
        <Stack gap={2}>
          <Text fw={700}>Set up</Text>
          <Text size="xs" c="dimmed">
            {done} of {data.items.length} done. Each item ticks itself once Antiphon sees it.
          </Text>
        </Stack>
        <CloseButton
          size="sm"
          aria-label="Dismiss the Set up checklist"
          disabled={dismiss.isPending}
          onClick={() => dismiss.mutate(true)}
          data-testid="setup-checklist-dismiss"
        />
      </Group>
      <Stack gap={6} mt="xs">
        {data.items.map((item) => (
          <Group key={item.id} gap={8} wrap="nowrap" align="flex-start" data-testid={`setup-item-${item.id}`} data-done={item.done}>
            {item.done ? (
              <TbCircleCheck size={18} color="var(--mantine-color-green-6)" style={{ flexShrink: 0, marginTop: 1 }} aria-label="Done" />
            ) : (
              <TbCircle size={18} color="var(--mantine-color-gray-5)" style={{ flexShrink: 0, marginTop: 1 }} aria-label="Not done" />
            )}
            <Stack gap={0} style={{ minWidth: 0 }}>
              <Anchor component={Link} to={item.guidePath} size="sm" fw={600} td={item.done ? 'line-through' : undefined} c={item.done ? 'dimmed' : undefined}>
                {item.title}
              </Anchor>
              <Text size="xs" c="dimmed">
                {item.detail}
              </Text>
            </Stack>
          </Group>
        ))}
      </Stack>
    </Paper>
  )
}

/** GitHub #241: on the Team flow pane: the repos that still use the built-in flow, with a link to the Flows guide. */
export function BuiltinFlowHint() {
  const guides = useGuides()
  const builtin = (guides.data?.repos ?? []).filter((r) => r.flows === 'builtin').map((r) => r.repo)
  if (builtin.length === 0) return null
  const named = builtin.length <= 3 ? builtin.join(', ') : `${builtin.slice(0, 3).join(', ')} and ${builtin.length - 3} more`
  return (
    <Group gap={6} wrap="nowrap" align="flex-start" data-testid="builtin-flow-hint">
      <TbRoute size={14} style={{ flexShrink: 0, marginTop: 3 }} />
      <Text size="xs" c="dimmed">
        {named} {builtin.length === 1 ? 'uses' : 'use'} the built-in flow (build, code review, merge).{' '}
        <Anchor component={Link} to={builtin.length === 1 ? `/guides/flows?repo=${encodeURIComponent(builtin[0])}` : '/guides/flows'} size="xs">
          Configure flows
        </Anchor>
      </Text>
    </Group>
  )
}
