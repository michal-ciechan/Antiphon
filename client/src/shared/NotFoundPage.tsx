import { Anchor, Button, Code, Group, Stack, Text, Title } from '@mantine/core'
import { Link, useLocation, useNavigate } from 'react-router'

const PLACES = [
  { to: '/', label: 'Home' }, { to: '/reviews', label: 'Reviews' }, { to: '/boards', label: 'Boards' }, { to: '/agents', label: 'Agents' },
  { to: '/orchestrator', label: 'Orchestrator' },
]

/** Suggestion `dead-links`: what an address the app does not have shows, inside the normal header. */
export function NotFoundPage() {
  const { pathname, search } = useLocation()
  const navigate = useNavigate()
  return (
    <Stack gap="xs" p="md" maw={640}>
      <Title order={3}>There is no page at this address</Title>
      <Text size="sm" style={{ overflowWrap: 'anywhere' }}><Code>{pathname + search}</Code></Text>
      <Text size="sm" c="dimmed">The link may be old, or part of it may be missing.</Text>
      <Group gap="md">
        <Button size="xs" variant="default" onClick={() => navigate(-1)}>Go back</Button>
        {PLACES.map(({ to, label }) => <Anchor key={to} component={Link} to={to} size="sm">{label}</Anchor>)}
      </Group>
    </Stack>
  )
}
