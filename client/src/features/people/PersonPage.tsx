import { Alert, Anchor, Badge, Button, Container, Group, Paper, Stack, Text, TextInput, Title } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useState } from 'react'
import { Link, useParams } from 'react-router'
import { getApiErrorMessage, getApiFieldErrors } from '../../api/client'
import { usePersonProfile, useUpdatePersonProfile, type PersonProfileDto } from '../../api/people'
import { defaultAlias } from '../../shared/people/avatarIdentity'
import { AvatarMark } from '../../shared/people/UserAvatar'
import { useResolvedPerson } from '../../shared/people/useResolvedPerson'

/**
 * GitHub #289 (CARD-2517): `/people/<login>`, a person's profile: the large avatar, identity, teams and role, links to their
 * pull requests and the review queue, and (for the person themselves, or an operator on a service account) the short alias
 * and display name editor.
 */
export function PersonPage() {
  const { login = '' } = useParams()
  const profile = usePersonProfile(login)
  if (profile.isPending)
    return (
      <Container size="sm" py="md">
        <Text c="dimmed">Loading…</Text>
      </Container>
    )
  if (profile.isError || !profile.data)
    return (
      <Container size="sm" py="md">
        <Alert color="gray" title="No such person">
          Nobody with the login @{login} has been seen here.
        </Alert>
      </Container>
    )
  return <PersonProfileView profile={profile.data} />
}

function PersonProfileView({ profile }: { profile: PersonProfileDto }) {
  const person = useResolvedPerson(profile.login, profile.displayName)
  const role = profile.isService ? 'Service account' : profile.isAdmin ? 'Admin' : profile.isOperator ? 'Operator' : 'Person'
  return (
    <Container size="sm" py="md" data-testid="person-page">
      <Stack gap="md">
        <Group gap="lg" wrap="nowrap" align="center">
          <AvatarMark person={person} size="lg" />
          <Stack gap={2} style={{ minWidth: 0 }}>
            <Title order={2}>{profile.displayName ?? `@${profile.login}`}</Title>
            <Text c="dimmed" size="sm">
              @{profile.login}
              {profile.identitySource ? ` · ${profile.identitySource}` : ''}
            </Text>
            <Group gap={4}>
              <Badge size="sm" variant="light" color={profile.isService ? 'gray' : 'active'} tt="none">
                {role}
              </Badge>
              {profile.teams.filter((t) => !t.includes('/')).map((t) => (
                <Badge key={t} size="sm" variant="outline" color="gray" tt="none">
                  {t}
                </Badge>
              ))}
            </Group>
          </Stack>
        </Group>

        <Paper withBorder p="sm">
          <Stack gap={4}>
            {profile.email && <Text size="sm">E-mail: {profile.email}</Text>}
            <Text size="sm">First seen: {new Date(profile.createdAt).toLocaleDateString()}</Text>
            {profile.lastSeenAt && <Text size="sm">Last seen: {new Date(profile.lastSeenAt).toLocaleString()}</Text>}
            <Group gap="md">
              <Anchor component={Link} to={`/reviews?q=${encodeURIComponent(`author:${profile.login}`)}`} size="sm">
                Their pull requests
              </Anchor>
              <Anchor component={Link} to="/review-queue" size="sm">
                Review queue
              </Anchor>
            </Group>
          </Stack>
        </Paper>

        {profile.canEdit && <ProfileEditor key={`${profile.displayName}|${profile.shortAlias}`} profile={profile} />}
      </Stack>
    </Container>
  )
}

function ProfileEditor({ profile }: { profile: PersonProfileDto }) {
  const update = useUpdatePersonProfile(profile.login)
  const [displayName, setDisplayName] = useState(profile.displayName ?? '')
  const [alias, setAlias] = useState(profile.shortAlias ?? '')
  const fieldErrors = update.isError ? getApiFieldErrors(update.error) : {}
  const save = () =>
    update.mutate(
      { displayName: displayName.trim() || null, shortAlias: alias.trim() || null },
      {
        onSuccess: () => notifications.show({ color: 'green', message: 'Profile saved' }),
        onError: (error) => notifications.show({ color: 'red', message: getApiErrorMessage(error, 'Could not save the profile') }),
      },
    )
  return (
    <Paper withBorder p="sm" data-testid="person-profile-editor">
      <Stack gap="xs">
        <Text fw={600} size="sm">
          {profile.isService ? 'Service account avatar' : 'Your avatar'}
        </Text>
        <TextInput
          label="Display name"
          description="Blank follows the code host's name."
          value={displayName}
          maxLength={200}
          onChange={(e) => setDisplayName(e.currentTarget.value)}
          error={fieldErrors.DisplayName ?? fieldErrors.displayName}
        />
        <TextInput
          label="Short alias"
          description={`Up to 3 letters or digits. Blank uses initials (${defaultAlias(profile.login, displayName.trim() || null)}).`}
          value={alias}
          maxLength={3}
          onChange={(e) => setAlias(e.currentTarget.value)}
          error={fieldErrors.ShortAlias ?? fieldErrors.shortAlias}
        />
        <Group justify="flex-end">
          <Button size="xs" loading={update.isPending} onClick={save}>
            Save
          </Button>
        </Group>
      </Stack>
    </Paper>
  )
}
