import { Avatar, Menu, Text, UnstyledButton } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import type { ReactNode } from 'react'
import { TbBrandGithub, TbKey, TbLogout } from 'react-icons/tb'
import { Link } from 'react-router'
import { getReviewAuthStatus, reviewAuthKeys, signOut } from '../api/reviewAuth'
import { ByoaIcon } from '../features/byoa/ByoaIcon'

function initials(name: string): string {
  const parts = name.trim().split(/[\s._-]+/).filter(Boolean)
  return ((parts[0]?.[0] ?? '') + (parts[1]?.[0] ?? '')).toUpperCase() || '?'
}

/** GitHub #113: the user menu's BYOA keys entry, in either mode. */
function ByoaKeysItem() {
  return (
    <Menu.Item component={Link} to="/byoa/keys" leftSection={<ByoaIcon size={14} />} data-testid="user-menu-byoa-keys">
      BYOA keys
    </Menu.Item>
  )
}

/** GitHub #159: the user menu's LLM credentials entry, in either mode. */
function CredentialsItem() {
  return (
    <Menu.Item component={Link} to="/credentials" leftSection={<TbKey size={14} />} data-testid="user-menu-credentials">
      LLM credentials
    </Menu.Item>
  )
}

/**
 * The header's user slot. With sign-in on (`Review:Auth:Mode` GitHub) it shows the signed-in GitHub
 * login, BYOA keys and a Sign out item; otherwise `fallback` (the single-operator avatar) opens a menu
 * with BYOA keys.
 */
export function UserMenu({ fallback }: { fallback: ReactNode }) {
  const status = useQuery({ queryKey: reviewAuthKeys.status, queryFn: getReviewAuthStatus, staleTime: 5 * 60_000, retry: false })
  const data = status.data
  if (!data || data.mode !== 'GitHub' || !data.signedIn || !data.login)
    return (
      <Menu position="bottom-end" withArrow>
        <Menu.Target>
          <UnstyledButton aria-label="User menu" data-testid="user-menu">
            {fallback}
          </UnstyledButton>
        </Menu.Target>
        <Menu.Dropdown>
          <ByoaKeysItem />
          <CredentialsItem />
        </Menu.Dropdown>
      </Menu>
    )
  const name = data.displayName ?? data.login
  return (
    <Menu position="bottom-end" withArrow>
      <Menu.Target>
        <UnstyledButton aria-label={`Signed in as ${data.login}`} data-testid="user-menu">
          <Avatar radius="xl" size="sm" color="active">
            {initials(name)}
          </Avatar>
        </UnstyledButton>
      </Menu.Target>
      <Menu.Dropdown>
        <Menu.Label>Signed in with GitHub</Menu.Label>
        <Menu.Item leftSection={<TbBrandGithub size={14} />} disabled style={{ cursor: 'default' }}>
          <Text size="sm" fw={600}>
            {name}
          </Text>
          {data.displayName && (
            <Text size="xs" c="dimmed">
              @{data.login}
            </Text>
          )}
        </Menu.Item>
        <Menu.Divider />
        <ByoaKeysItem />
        <CredentialsItem />
        <Menu.Item leftSection={<TbLogout size={14} />} onClick={signOut} data-testid="user-menu-sign-out">
          Sign out
        </Menu.Item>
      </Menu.Dropdown>
    </Menu>
  )
}
