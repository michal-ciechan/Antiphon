import { useState } from 'react'
import { Badge, Button, Group, Popover, Stack, Text, TextInput, UnstyledButton } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { TbUser } from 'react-icons/tb'
import { getApiErrorMessage } from '../../api/client'
import { useMe, useSetCardOwner } from '../../api/teamHome'
import { UserAvatar } from '../../shared/people/UserAvatar'

/**
 * GitHub #235: who owns the card (their Needs me gets its decisions and blocked questions). Click to hand it to someone,
 * take it, or clear it.
 */
export function CardOwnerBadge({ cardId, ownerLogin, createdByLogin }: { cardId: string; ownerLogin?: string | null; createdByLogin?: string | null }) {
  const me = useMe()
  const setOwner = useSetCardOwner()
  const [open, setOpen] = useState(false)
  const [value, setValue] = useState(ownerLogin ?? '')
  const save = (login: string | null) =>
    setOwner.mutate(
      { cardId, ownerLogin: login },
      {
        onSuccess: () => {
          setOpen(false)
          notifications.show({ color: 'green', message: login ? `Owner: @${login.replace(/^@/, '')}` : 'Owner cleared' })
        },
        onError: (error) => notifications.show({ color: 'red', message: getApiErrorMessage(error, 'Could not change the owner') }),
      },
    )
  const myLogin = me.data && !me.data.isBootstrapAdmin ? me.data.login : null

  return (
    <Popover opened={open} onChange={setOpen} position="bottom-start" withArrow shadow="md">
      <Popover.Target>
        <UnstyledButton onClick={() => { setValue(ownerLogin ?? ''); setOpen((o) => !o) }} aria-label="Card owner">
          {ownerLogin ? (
            <Group gap={4} wrap="nowrap" data-testid="card-owner">
              <UserAvatar login={ownerLogin} size="md" link={false} hoverCard={false} />
              <Text size="xs" c="dimmed">
                owner
              </Text>
            </Group>
          ) : (
            <Badge variant="outline" color="gray" leftSection={<TbUser size={12} />} data-testid="card-owner">
              No owner
            </Badge>
          )}
        </UnstyledButton>
      </Popover.Target>
      <Popover.Dropdown>
        <Stack gap="xs" w={260}>
          <TextInput size="xs" label="Owner (code-host login)" placeholder="e.g. alice" value={value} onChange={(e) => setValue(e.currentTarget.value)} />
          {createdByLogin && (
            <Group gap={4} wrap="nowrap">
              <Text size="xs" c="dimmed">
                Created by
              </Text>
              <UserAvatar login={createdByLogin} size="sm" withName />
            </Group>
          )}
          <Group gap={6} justify="flex-end">
            {ownerLogin && (
              <Button size="compact-xs" variant="subtle" color="gray" loading={setOwner.isPending} onClick={() => save(null)}>
                Clear
              </Button>
            )}
            {myLogin && myLogin !== ownerLogin && (
              <Button size="compact-xs" variant="light" loading={setOwner.isPending} onClick={() => save(myLogin)}>
                Take it
              </Button>
            )}
            <Button size="compact-xs" disabled={value.trim().length === 0} loading={setOwner.isPending} onClick={() => save(value.trim())}>
              Save
            </Button>
          </Group>
        </Stack>
      </Popover.Dropdown>
    </Popover>
  )
}
