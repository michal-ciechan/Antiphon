import { Stack, Text } from '@mantine/core'
import type { ReviewVerification } from '../../../../api/reviewEngine'

export function VerificationDetails({ verification }: { verification?: ReviewVerification | null }) {
  if (!verification) return null
  const { facts, worth, factsReason, worthReason } = verification
  return (
    <Stack gap={0}>
      <Text size="xs" c="dimmed">
        Facts hold {facts?.toFixed(2) ?? 'unscored'}{factsReason ? ` · ${factsReason}` : ''}
      </Text>
      <Text size="xs" c="dimmed">
        Worth raising {worth?.toFixed(2) ?? 'unscored'}{worthReason ? ` · ${worthReason}` : ''}
      </Text>
    </Stack>
  )
}
