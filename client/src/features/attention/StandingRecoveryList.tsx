import { Anchor, Paper, Stack, Text } from '@mantine/core'
import { Link } from 'react-router'

interface RecoveryLink {
  id: string
  name: string
  guidance: string
}

export function StandingRecoveryList({ items }: { items: RecoveryLink[] }) {
  if (!items.length) return null
  return (
    <Paper component="section" aria-label="Agent recovery" withBorder p="xs" mb="xs" style={{ borderColor: 'var(--mantine-color-danger-6)' }}>
      <Stack gap={4}>
        <Text size="sm" fw={700} c="danger">Agent recovery ({items.length})</Text>
        {items.map(({ id, name, guidance }) => (
          <Anchor key={id} component={Link} to={`/agents?agent=${id}`} size="sm" style={{ overflowWrap: 'anywhere' }}>
            <strong>{name}</strong> · {guidance}
          </Anchor>
        ))}
      </Stack>
    </Paper>
  )
}
