import { Button, Menu, Stack, Text, TextInput, UnstyledButton } from '@mantine/core'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useState, type ReactNode } from 'react'
import { TbBrandGithub, TbKey, TbLogout, TbUser, TbUsers } from 'react-icons/tb'
import { Link } from 'react-router'
import { reviewEngineKeys, type ReviewViewerDto } from '../api/reviewEngine'
import { ApiError } from '../api/client'
import { signOut, useReviewAuthStatus, viewerKeyOf } from '../api/reviewAuth'
import { teamHomeKeys } from '../api/teamHome'
import { ByoaIcon } from '../features/byoa/ByoaIcon'
import { reviewApi } from '../features/review/reviewApi'
import { useReviewMe } from '../features/review/useReview'
import { AvatarDisc } from './people/UserAvatar'
import { usePersonLook } from './people/usePersonLook'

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
  // CARD-2933: only the sign-in check runs with the page, and it is asked fresh on mount, focus and menu open. The
  // viewer and identity reads wait for the menu's first open; the avatar's people/avatars reads run only for a
  // signed-in person (SignedInAvatar).
  const status = useReviewAuthStatus()
  // CARD-2933 review: the viewer and identity answers are kept per signed-in viewer, read again on every open and on focus,
  // and the editor is rebuilt for each identity, so a person changed in another tab never finds the previous one's editor.
  const viewerKey = viewerKeyOf(status)
  const [opened, setOpened] = useState(false)
  const [changed, setChanged] = useState(false)
  const viewer = useReviewMe({ enabled: opened && viewerKey !== undefined, viewer: viewerKey })
  const identities = useQuery({
    queryKey: [...reviewEngineKeys.identities, viewerKey ?? null],
    queryFn: () => reviewApi().getIdentities(),
    staleTime: 0,
    refetchOnWindowFocus: true,
    retry: false,
    enabled: opened && viewerKey !== undefined,
  })
  const onOpen = () => {
    setChanged(false)
    void status.refetch()
    if (opened) {
      void identities.refetch()
      void viewer.refetch()
    }
    setOpened(true)
  }
  const queryClient = useQueryClient()
  const save = useMutation({
    // The identity the editor showed goes with the login: the server refuses it when another person is signed in now.
    mutationFn: ({ login, identity }: { login: string | null; identity: string }) => reviewApi().putIdentity({ login, identity }),
    onError: (error) => {
      if (!(error instanceof ApiError && error.status === 409)) return
      setChanged(true)
      void status.refetch()
      void queryClient.invalidateQueries({ queryKey: reviewEngineKeys.me })
      void queryClient.invalidateQueries({ queryKey: reviewEngineKeys.identities })
    },
    onSuccess: async () => {
      // CARD-2933: a saved login is another viewer: drop the count read for the previous one (the header's notice then
      // starts from the next count, and a late answer for the old viewer has nowhere to land).
      queryClient.removeQueries({ queryKey: teamHomeKeys.count })
      await queryClient.invalidateQueries({ queryKey: reviewEngineKeys.me })
      await queryClient.invalidateQueries({ queryKey: reviewEngineKeys.identities })
    },
  })
  const data = status.data
  const savedLogin = identities.data?.items[0]?.login ?? ''
  // CARD-2933 review 2: the name shown comes from the viewer read and the identity saved from the identities read; they are
  // shown (and Save offered) only when both are settled and name the same identity, so the page never shows A while saving
  // for B. Still reading, or the two disagreeing, shows "loading" and no Save.
  const settled = viewer.isSuccess && identities.isSuccess && !viewer.isFetching && !identities.isFetching && !status.isFetching
  const sameIdentity = settled
    && (viewer.data.identity ?? '').toLowerCase() === identities.data.identity.toLowerCase()
  const waiting = opened && (viewer.isFetching || identities.isFetching || status.isFetching || (settled && !sameIdentity))
  const signInMode = data?.mode === 'GitHub' || data?.mode === 'Oidc'
  if (!data || !signInMode || !data.signedIn || !data.login)
    return (
      <Menu position="bottom-end" withArrow onOpen={onOpen}>
        <Menu.Target>
          <UnstyledButton aria-label="User menu" data-testid="user-menu">
            {fallback}
          </UnstyledButton>
        </Menu.Target>
        <Menu.Dropdown>
          {waiting ? (
            <Text size="xs" c="dimmed" data-testid="user-menu-identity-loading">
              Loading who is signed in…
            </Text>
          ) : (
            <IdentityFacts viewer={viewer.data} />
          )}
          {/* Only an identity the viewer read agrees with gets an editor: a refreshing, failed or disagreeing read has none. */}
          {!waiting && sameIdentity && identities.data.canEdit ? (
            <IdentityLoginEditor key={`${viewerKey}|${identities.data.identity}`} initial={savedLogin}
              onSave={(login) => save.mutate({ login, identity: identities.data.identity })} />
          ) : null}
          {changed ? (
            <Text size="xs" c="orange" data-testid="user-menu-identity-changed">
              The signed-in person changed, so nothing was saved. The menu shows who is signed in now.
            </Text>
          ) : null}
          <ByoaKeysItem />
          <CredentialsItem />
        </Menu.Dropdown>
      </Menu>
    )
  const name = data.displayName ?? data.login
  return (
    <Menu position="bottom-end" withArrow onOpen={onOpen}>
      <Menu.Target>
        <UnstyledButton aria-label={`Signed in as ${data.login}`} data-testid="user-menu">
          <SignedInAvatar login={data.login} displayName={data.displayName} />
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
        <Menu.Item component={Link} to={`/people/${encodeURIComponent(data.login)}`} leftSection={<TbUser size={14} />}
          data-testid="user-menu-profile">
          Your profile
        </Menu.Item>
        <Menu.Item component={Link} to="/people" leftSection={<TbUsers size={14} />} data-testid="user-menu-people">
          People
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

/** GitHub #289: the header shows the signed-in person as their avatar (chosen icon or alias, on their colour). Its own
 * component so the people and avatar reads run only for a signed-in person; until they load the disc shows the alias. */
function SignedInAvatar({ login, displayName }: { login: string; displayName?: string | null }) {
  const look = usePersonLook(login, displayName)
  return <AvatarDisc look={look} size={26} />
}
