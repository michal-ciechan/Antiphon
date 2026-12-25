import { Group, Text, Tooltip } from '@mantine/core'
import { ByoaIcon } from './ByoaIcon'

/**
 * GitHub #133: the "via BYOA" mark beside a person in stored history (a finding response, a gate decision): the person
 * acted through a BYOA key, so an agent did it on their behalf. Renders nothing for an action made directly.
 */
export function ViaByoaMark({ via }: { via: boolean | null | undefined }) {
  if (!via) return null
  return (
    <Tooltip label="Done by an AI agent with this person's BYOA (bring your own agent) key">
      <Group gap={2} wrap="nowrap" data-testid="via-byoa" style={{ display: 'inline-flex' }}>
        <ByoaIcon size={12} />
        <Text size="xs" c="dimmed" style={{ whiteSpace: 'nowrap' }}>
          via BYOA
        </Text>
      </Group>
    </Tooltip>
  )
}
