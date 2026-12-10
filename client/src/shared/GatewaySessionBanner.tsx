import { Alert, Button, Group, Text } from '@mantine/core'
import { useSyncExternalStore } from 'react'
import {
  GATEWAY_SESSION_EXPIRED_MESSAGE,
  gatewaySessionExpired,
  retryGatewaySignIn,
  subscribeGatewaySession,
} from '../api/gatewaySession'

/**
 * GitHub #223: after one reload fails to restore an expired gateway session, say so and offer
 * another document navigation (the gateway's own login redirect).
 */
export function GatewaySessionBanner({ onSignIn = () => retryGatewaySignIn() }: { onSignIn?: () => void }) {
  const expired = useSyncExternalStore(subscribeGatewaySession, gatewaySessionExpired, gatewaySessionExpired)
  if (!expired) return null
  return (
    <Alert
      color="yellow"
      variant="filled"
      radius={0}
      style={{ position: 'sticky', top: 0, zIndex: 400 }}
      data-testid="gateway-session-expired"
    >
      <Group justify="space-between" wrap="nowrap" gap="md">
        <Text size="sm" fw={600}>
          {GATEWAY_SESSION_EXPIRED_MESSAGE}
        </Text>
        <Button size="xs" color="dark" onClick={onSignIn} data-testid="gateway-session-sign-in">
          Sign in again
        </Button>
      </Group>
    </Alert>
  )
}
