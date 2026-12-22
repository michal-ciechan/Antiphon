import { Alert, Button, Group, Modal, Stack, Text } from '@mantine/core'
import type { ReactNode } from 'react'

/** Suggestion `revoke`: asks before a key is switched off for good, and says which key and who still uses it. */
export function RevokeKeyModal({ name, facts, effect, busy, error, onRevoke, onClose }: {
  /** The key being asked about; null while nothing is. */
  name: string | null
  facts: ReactNode
  effect: string
  busy: boolean
  error: string | null
  onRevoke: () => void
  onClose: () => void
}) {
  return (
    <Modal opened={name !== null} onClose={() => { if (!busy) onClose() }} title={`Revoke “${name ?? ''}”?`}
      transitionProps={{ duration: 0 }}>
      <Stack gap="xs">
        <Text size="sm">{facts}</Text>
        <Text size="sm">{effect} This cannot be undone.</Text>
        {error && <Alert color="danger" variant="light" role="alert">{error}</Alert>}
        <Group justify="flex-end" gap="xs">
          <Button size="xs" variant="default" onClick={onClose} disabled={busy} data-autofocus>Keep it</Button>
          <Button size="xs" color="danger" onClick={onRevoke} loading={busy}>Revoke “{name}”</Button>
        </Group>
      </Stack>
    </Modal>
  )
}
