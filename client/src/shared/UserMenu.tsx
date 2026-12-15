import { Button, Menu, Stack, Text, TextInput, UnstyledButton } from '@mantine/core'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useState, type ReactNode } from 'react'
import { TbBrandGithub, TbKey, TbLogout, TbUserCircle } from 'react-icons/tb'
import { Link } from 'react-router'
import { reviewEngineKeys, type ReviewViewerDto } from '../api/reviewEngine'
import { getReviewAuthStatus, reviewAuthKeys, signOut } from '../api/reviewAuth'
import { ByoaIcon } from '../features/byoa/ByoaIcon'
import { reviewApi } from '../features/review/reviewApi'
import { useReviewMe } from '../features/review/useReview'
import { AvatarMark } from './people/UserAvatar'
import { useResolvedPerson } from './people/useResolvedPerson'

/** GitHub #289 (CARD-2517): the signed-in person's own avatar (alias and colour as everywhere else). */
function HeaderAvatar({ login, displayName }: { login: string; displayName: string | null }) {
  const person = useResolvedPerson(login, displayName)
  return <AvatarMark person={person} size="md" />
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

/** Identity, the step that produced the login, and the mapped login when it differs from the identity. */
function IdentityFacts({ viewer }: { viewer: ReviewViewerDto | undefined }) {
  if (!viewer?.identity && !viewer?.loginSource) return null
  return (
    <>
      {viewer.identity ? (
        <Text size="sm" data-testid="user-menu-identity">
          {viewer.identity}
        </Text>
      ) : null}
      {viewer.loginSource ? (
        <Text size="xs" c="dimmed" data-testid="user-menu-login-source">
          {viewer.loginSource}
        </Text>
      ) : null}
      {viewer.identity && viewer.login !== viewer.identity ? (
        <Text size="xs" data-testid="user-menu-mapped-login">
          {viewer.login}
        </Text>
      ) : null}
    </>
  )
}

/** The input is mounted only once identities have loaded, so the saved login is the first value. */
function IdentityLoginEditor({ initial, onSave }: { initial: string; onSave: (login: string | null) => void }) {
  const [value, setValue] = useState(initial)
  return (
    <Stack gap={6}>
      <TextInput
        aria-label="GitHub login"
        size="xs"
        data-testid="user-menu-identity-login"
        value={value}
        onChange={(event) => setValue(event.currentTarget.value)}
      />
      <Button size="xs" data-testid="user-menu-identity-save" onClick={() => onSave(value.trim() === '' ? null : value.trim())}>
        Save
      </Button>
    </Stack>
  )
}

/**
 * The header's user slot. With sign-in on (`Review:Auth:Mode` GitHub) it shows the signed-in GitHub
 * login, BYOA keys and a Sign out item; otherwise `fallback` (the single-operator avatar) opens a menu
 * with BYOA keys. Both menus show the mapped identity when `GET /api/review-me` has it. A header viewer
 * who can edit saves a GitHub login; GitHub sign-in has no input. Missing review data still opens today's menu.
 */
export function UserMenu({ fallback }: { fallback: ReactNode }) {
  const status = useQuery({ queryKey: reviewAuthKeys.status, queryFn: getReviewAuthStatus, staleTime: 5 * 60_000, retry: false })
  const viewer = useReviewMe()
  const identities = useQuery({
    queryKey: reviewEngineKeys.identities,
    queryFn: () => reviewApi().getIdentities(),
    staleTime: 5 * 60_000,
    retry: false,
  })
  const queryClient = useQueryClient()
  const save = useMutation({
    mutationFn: (login: string | null) => reviewApi().putIdentity({ login }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: reviewEngineKeys.me })
      await queryClient.invalidateQueries({ queryKey: reviewEngineKeys.identities })
    },
  })
  const data = status.data
  const savedLogin = identities.data?.items[0]?.login ?? ''
  const signInMode = data?.mode === 'GitHub' || data?.mode === 'Oidc'
  if (!data || !signInMode || !data.signedIn || !data.login)
    return (
      <Menu position="bottom-end" withArrow>
        <Menu.Target>
          <UnstyledButton aria-label="User menu" data-testid="user-menu">
            {fallback}
          </UnstyledButton>
        </Menu.Target>
        <Menu.Dropdown>
          <IdentityFacts viewer={viewer.data} />
          {identities.data?.canEdit ? (
            <IdentityLoginEditor initial={savedLogin} onSave={(login) => save.mutate(login)} />
          ) : null}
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
          <HeaderAvatar login={data.login} displayName={data.displayName} />
        </UnstyledButton>
      </Menu.Target>
      <Menu.Dropdown>
        <Menu.Label>{data.mode === 'GitHub' ? 'Signed in with GitHub' : 'Signed in with OIDC'}</Menu.Label>
        <IdentityFacts viewer={viewer.data} />
        <Menu.Item
          leftSection={data.mode === 'GitHub' ? <TbBrandGithub size={14} /> : undefined}
          disabled
          style={{ cursor: 'default' }}
        >
          <Text size="sm" fw={600}>
            {name}
          </Text>
          {data.displayName && (
            <Text size="xs" c="dimmed">
              @{data.login}
            </Text>
          )}
        </Menu.Item>
        <Menu.Item component={Link} to={`/people/${encodeURIComponent(data.login)}`} leftSection={<TbUserCircle size={14} />}
          data-testid="user-menu-profile">
          Your profile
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
