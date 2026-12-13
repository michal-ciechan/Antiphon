import { Alert, Anchor, Button, Group, Text } from '@mantine/core'
import { TbBook, TbRoute } from 'react-icons/tb'
import { Link } from 'react-router'
import { useGuides } from '../../api/guides'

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
          Needs me below lists what waits on you: reviews of your pull requests and anything a teammate or an agent asked you. To set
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
        Add a repo and its pull requests are reviewed, each change shows its stages here, and what waits on you lands in Needs me.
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
