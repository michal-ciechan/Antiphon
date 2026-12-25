import { Alert, Anchor, Badge, Button, Card, Group, Image, Loader, SegmentedControl, SimpleGrid, Stack, Table, Text, TextInput, Title } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import { Link, useParams } from 'react-router'
import {
  useAvatarConfig,
  useAvatarDecision,
  usePersonProfile,
  useSavePersonProfile,
  type AvatarConfigDto,
  type PersonGateDto,
  type PersonProfileDto,
} from '../../api/people'
import { useMe } from '../../api/teamHome'
import { reviewCostsApi } from '../../api/reviewCosts'
import type { GateKind } from '../../api/reviewEngine'
import { PrRef } from '../../shared/PrRef'
import { avatarIconUrl, defaultAlias, isServiceLogin, type AvatarLook } from '../../shared/people/avatars'
import { AvatarDisc, UserAvatar } from '../../shared/people/UserAvatar'
import { usePersonLook } from '../../shared/people/usePersonLook'
import { GateKindBadge, RunStatusBadge } from '../review/components/ReviewBadges'
import { RunPrRef } from '../review/components/RunPrRef'
import { fmtCost, fmtWorkingShort } from '../review/reviewFormat'
import { useReviewRuns } from '../review/useReview'
import { AvatarUploader } from './AvatarUploader'
import { IconPicker } from './IconPicker'
import { aliasError } from './profileForm'
import { PhoneTable } from '../../shared/PhoneTable'

/**
 * GitHub #289: `/people/<login>`: who a person is (identities, teams, local time), the avatar and alias editor (for the person, or an
 * operator for anyone, service accounts included), what waits on them and on their PRs, their open runs, and their review stats and
 * costs over the last 30 days (#276).
 */
export function PersonProfilePage() {
  const { login = '' } = useParams()
  const profile = usePersonProfile(login)
  // Here rather than in the editor: a save remounts the editor (keyed below), and "Saved" must outlive it.
  const save = useSavePersonProfile(login)
  const config = useAvatarConfig()
  const me = useMe()
  const isOperator = me.data?.isOperator ?? false
  if (profile.isLoading) return <Loader m="xl" />
  if (profile.isError || !profile.data)
    return (
      <Alert color="red" m="md" title="Could not load the profile">
        {profile.error instanceof Error ? profile.error.message : `No profile for @${login}`}
      </Alert>
    )
  const p = profile.data
  return (
    <Stack gap="lg" p="md" maw={1100} data-testid="person-profile">
      <ProfileHeader profile={p} />
      {/* Keyed on the stored values: a save (or another tab's) starts the form from what was stored. */}
      {p.pendingUploadUrl && <PendingPicture profile={p} isOperator={isOperator} />}
      {p.canEdit && (
        <ProfileEditor key={`${p.displayName}|${p.chosenAlias}|${p.avatarIcon}|${p.avatar?.kind}|${p.avatar?.url}`} profile={p} save={save}
          config={config.data} isOperator={isOperator} />
      )}
      <GateList id="queue" title="Waiting on them" empty="Nothing is assigned to them." gates={p.reviewing} who="author" />
      <GateList id="prs" title="Their PRs waiting" empty="None of their pull requests waits on anyone." gates={p.prsWaiting} who="assignee" />
      <OpenRuns login={p.login} />
      <ReviewStats login={p.login} />
    </Stack>
  )
}

function ProfileHeader({ profile: p }: { profile: PersonProfileDto }) {
  const look = usePersonLook(p.login, p.displayName)
  const localTime = p.timeZone ? localTimeIn(p.timeZone) : null
  return (
    <Group gap="lg" align="flex-start" wrap="nowrap">
      <AvatarDisc look={look} size={72} />
      <Stack gap={4} style={{ minWidth: 0 }}>
        <Group gap="xs">
          <Title order={2}>{p.displayName ?? p.login}</Title>
          {p.isOperator && <Badge variant="light">operator</Badge>}
          {isServiceLogin(p.login) && <Badge variant="light" color="gray">service account</Badge>}
        </Group>
        <Text c="dimmed" size="sm">
          @{p.login} · alias {p.shortAlias}
          {p.lastSeenAt ? ` · last seen ${new Date(p.lastSeenAt).toLocaleString()}` : ''}
        </Text>
        {p.email && <Text size="sm">{p.email}</Text>}
        {localTime && (
          <Text size="sm" c="dimmed">
            Local time {localTime} ({p.timeZone})
          </Text>
        )}
        <Group gap={6} data-testid="person-teams">
          {p.teams.length === 0 ? (
            <Text size="sm" c="dimmed">
              No teams
            </Text>
          ) : (
            p.teams.map((t) => (
              <Badge key={t} variant="outline" color="indigo" tt="none">
                {t}
              </Badge>
            ))
          )}
        </Group>
        <Group gap="md" data-testid="person-identities">
          {p.identities.map((i) =>
            i.url ? (
              <Anchor key={`${i.provider}:${i.handle}`} href={i.url} target="_blank" rel="noopener noreferrer" size="sm">
                {i.provider} {i.handle}
              </Anchor>
            ) : (
              <Text key={`${i.provider}:${i.handle}`} size="sm">
                {i.provider} {i.handle}
              </Text>
            ),
          )}
          {p.identitySource && (
            <Text size="sm" c="dimmed">
              signs in via {p.identitySource}
            </Text>
          )}
        </Group>
      </Stack>
    </Group>
  )
}

type AvatarKind = 'icon' | 'alias' | 'upload'

/**
 * GitHub #289: the person's (or, for an operator, anyone's) display name, alias and avatar. GitHub #290: the avatar is an icon from the
 * shipped set, the alias, or an uploaded picture; an operator may also reset it (a new random icon, as on first sight).
 */
function ProfileEditor({
  profile: p,
  save,
  config,
  isOperator,
}: {
  profile: PersonProfileDto
  save: ReturnType<typeof useSavePersonProfile>
  config: AvatarConfigDto | undefined
  isOperator: boolean
}) {
  const look = usePersonLook(p.login, p.displayName)
  const [displayName, setDisplayName] = useState(p.displayName ?? '')
  const [alias, setAlias] = useState(p.chosenAlias ?? '')
  const [kind, setKind] = useState<AvatarKind>(p.avatar?.kind ?? (p.avatarIcon ? 'icon' : 'alias'))
  const [icon, setIcon] = useState<string | null>(p.avatar?.icon ?? p.avatarIcon)
  const decision = useAvatarDecision()
  const error = aliasError(alias)
  const shownAlias = alias.trim().toUpperCase() || defaultAlias(displayName, p.login)
  const hasPicture = p.avatar?.kind === 'upload' && !!p.avatar.url
  const badge = config?.style === 'IconWithAlias'
  const preview: AvatarLook =
    kind === 'upload' && hasPicture
      ? { alias: shownAlias, color: look.color, kind: 'upload', icon, imageUrl: p.avatar?.url ?? null, displayName: displayName || null, badge }
      : kind === 'icon' && icon
        ? { alias: shownAlias, color: look.color, kind: 'icon', icon, imageUrl: avatarIconUrl(icon), displayName: displayName || null, badge }
        : { alias: shownAlias, color: look.color, kind: 'alias', icon: null, imageUrl: null, displayName: displayName || null, badge: false }
  const reserved = new Set((config?.reserved ?? []).map((r) => r.key))
  const blocked = !!error || (kind === 'icon' && !icon) || (kind === 'upload' && !hasPicture)
  return (
    <Card withBorder data-testid="person-profile-editor">
      <Stack gap="sm">
        <Group justify="space-between">
          <Title order={4}>Avatar and name</Title>
          <AvatarDisc look={preview} size={48} />
        </Group>
        <Group align="flex-start" grow>
          <TextInput label="Display name" description="Blank: the name the sign-in reports" value={displayName} maxLength={100}
            onChange={(e) => setDisplayName(e.currentTarget.value)} data-testid="person-display-name" />
          <TextInput label="Short alias" description={`Up to 3 characters; blank: initials (${defaultAlias(displayName, p.login)})`}
            value={alias} onChange={(e) => setAlias(e.currentTarget.value)} error={error} data-testid="person-alias" />
        </Group>
        <SegmentedControl value={kind} onChange={(v) => setKind(v as AvatarKind)} data-testid="person-avatar-kind" w="fit-content"
          data={[
            { value: 'icon', label: 'Icon' },
            { value: 'alias', label: 'Alias' },
            { value: 'upload', label: 'Picture' },
          ]} />
        {kind === 'icon' &&
          (config ? (
            <IconPicker icons={config.icons} reserved={reserved} value={icon} color={look.color} canUseReserved={isOperator} onChange={setIcon} />
          ) : (
            <Loader size="sm" />
          ))}
        {kind === 'alias' && (
          <Text size="sm" c="dimmed">
            The avatar shows the alias on {p.login}'s colour.
          </Text>
        )}
        {kind === 'upload' && (
          <Stack gap="xs">
            <Text size="sm" c="dimmed">
              {hasPicture ? 'Showing the uploaded picture. Upload another to replace it.' : 'Upload a picture to show it.'}
            </Text>
            {config && <AvatarUploader login={p.login} config={config} isOperator={isOperator} />}
          </Stack>
        )}
        {save.isError && (
          <Alert color="red">{save.error instanceof Error ? save.error.message : 'Could not save the profile'}</Alert>
        )}
        {decision.isError && (
          <Alert color="red">{decision.error instanceof Error ? decision.error.message : 'Could not reset the avatar'}</Alert>
        )}
        <Group>
          <Button loading={save.isPending} disabled={blocked} data-testid="person-profile-save"
            onClick={() =>
              save.mutate({
                displayName: displayName.trim() || null,
                shortAlias: alias.trim() || null,
                avatarIcon: kind === 'alias' ? null : icon,
                avatarKind: kind,
              })
            }>
            Save
          </Button>
          {isOperator && (
            <Button variant="default" color="red" loading={decision.isPending} data-testid="person-avatar-reset"
              onClick={() => decision.mutate({ login: p.login, action: 'reset' })}>
              Reset avatar
            </Button>
          )}
          {save.isSuccess && (
            <Text size="sm" c="dimmed">
              Saved
            </Text>
          )}
        </Group>
      </Stack>
    </Card>
  )
}

/** GitHub #290: an uploaded picture waiting for an operator; an operator approves or rejects it here. */
function PendingPicture({ profile: p, isOperator }: { profile: PersonProfileDto; isOperator: boolean }) {
  const decision = useAvatarDecision()
  return (
    <Alert color="yellow" title="New picture waiting for approval" data-testid="person-pending-picture">
      <Group gap="md">
        <Image src={p.pendingUploadUrl} alt={`Picture uploaded for @${p.login}`} w={64} h={64} radius="xl" />
        {isOperator ? (
          <Group gap="xs">
            <Button size="xs" loading={decision.isPending} onClick={() => decision.mutate({ login: p.login, action: 'approve' })}>
              Approve
            </Button>
            <Button size="xs" variant="default" color="red" loading={decision.isPending}
              onClick={() => decision.mutate({ login: p.login, action: 'reject' })}>
              Reject
            </Button>
          </Group>
        ) : (
          <Text size="sm">Others see it once an operator approves it.</Text>
        )}
      </Group>
    </Alert>
  )
}

function GateList({ id, title, empty, gates, who }: { id: string; title: string; empty: string; gates: PersonGateDto[]; who: 'author' | 'assignee' }) {
  return (
    <Stack gap="xs" id={id}>
      <Title order={4}>
        {title} ({gates.length})
      </Title>
      {gates.length === 0 ? (
        <Text size="sm" c="dimmed">
          {empty}
        </Text>
      ) : (
        <PhoneTable
          phone={{ rows: [{ as: 'fit', order: 1 }, 'line', { as: 'fit', order: 1 }, { as: 'grow', order: 1 }, { as: 'fit', order: 1 }] }}
          data-testid={`person-gates-${id}`}>
          <Table.Tbody>
            {gates.map((g) => (
              <Table.Tr key={g.gateId}>
                <Table.Td>
                  <PrRef repo={g.repo} number={g.prNumber} url={g.url} runId={g.runId} />
                </Table.Td>
                <Table.Td>
                  <Anchor component={Link} to={`/reviews/${g.runId}`} size="sm">
                    {g.title}
                  </Anchor>
                </Table.Td>
                <Table.Td>
                  <GateKindBadge kind={g.kind as GateKind} />
                </Table.Td>
                <Table.Td>
                  {who === 'assignee' ? (
                    g.assigneeLogin ? <UserAvatar login={g.assigneeLogin} room="medium" /> : <Text size="xs" c="dimmed">{g.teamKey ?? 'Unassigned'}</Text>
                  ) : (
                    <Text size="xs" c="dimmed">{g.teamKey ?? ''}</Text>
                  )}
                </Table.Td>
                <Table.Td>
                  <Text size="xs" c={g.slaState === 'Breached' ? 'red' : 'dimmed'}>
                    {g.slaWorkingMinutes > 0
                      ? `${fmtWorkingShort(g.ageWorkingMinutes)} / ${fmtWorkingShort(g.slaWorkingMinutes)}`
                      : fmtWorkingShort(g.ageWorkingMinutes)}
                  </Text>
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </PhoneTable>
      )}
    </Stack>
  )
}

function OpenRuns({ login }: { login: string }) {
  const runs = useReviewRuns({ q: `author:${login}`, active: true })
  const items = (runs.data?.items ?? []).slice(0, 20)
  return (
    <Stack gap="xs">
      <Group justify="space-between">
        <Title order={4}>Open pull requests and runs ({runs.data?.total ?? 0})</Title>
        <Anchor component={Link} to={`/reviews?q=${encodeURIComponent(`author:${login}`)}`} size="sm">
          All their runs
        </Anchor>
      </Group>
      {runs.isLoading ? (
        <Loader size="sm" />
      ) : items.length === 0 ? (
        <Text size="sm" c="dimmed">
          No open runs.
        </Text>
      ) : (
        <PhoneTable
          phone={{ rows: [{ as: 'fit', order: 1 }, 'line', { as: 'fit', order: 1 }] }} data-testid="person-open-runs">
          <Table.Tbody>
            {items.map((run) => (
              <Table.Tr key={run.id}>
                <Table.Td>
                  <RunPrRef run={run} />
                </Table.Td>
                <Table.Td>
                  <Anchor component={Link} to={`/reviews/${run.id}`} size="sm">
                    {run.subject.title}
                  </Anchor>
                </Table.Td>
                <Table.Td>
                  <RunStatusBadge status={run.status} size="xs" />
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </PhoneTable>
      )}
    </Stack>
  )
}

function ReviewStats({ login }: { login: string }) {
  const report = useQuery({
    queryKey: ['people', 'costs', login.toLowerCase()],
    queryFn: () => reviewCostsApi.report('authors', { days: 30, bots: true, teamBy: 'author' }),
    staleTime: 5 * 60_000,
    retry: false,
  })
  const row = report.data?.rows.find((r) => r.key.replace(/^@/, '').toLowerCase() === login.toLowerCase())
  return (
    <Stack gap="xs" data-testid="person-review-stats">
      <Group justify="space-between">
        <Title order={4}>Reviews of their PRs, last 30 days</Title>
        <Group gap="sm">
          {/* GitHub #298: the person's stats page (the personal stats digest links to it). */}
          <Anchor component={Link} to={`/reviews/stats/people/${encodeURIComponent(login)}`} size="sm">
            Review stats
          </Anchor>
          <Anchor component={Link} to="/reviews/costs" size="sm">
            Costs by author
          </Anchor>
        </Group>
      </Group>
      {report.isLoading ? (
        <Loader size="sm" />
      ) : !row ? (
        <Text size="sm" c="dimmed">
          {report.isError ? 'Review costs are not available.' : 'No reviewed pull requests in the last 30 days.'}
        </Text>
      ) : (
        <SimpleGrid cols={{ base: 2, sm: 5 }}>
          <Stat label="Pull requests" value={String(row.pullRequests)} />
          <Stat label="Rounds" value={`${row.rounds} (median ${row.roundsPerPrMedian}/PR)`} />
          <Stat label="Findings" value={`${row.findingsRaised} raised, ${row.findingsFixed} fixed`} />
          <Stat label="Cost" value={fmtCost(row.costUsd)} />
          <Stat label="Cost per PR" value={fmtCost(row.costPerPr)} />
        </SimpleGrid>
      )}
    </Stack>
  )
}

function Stat({ label, value }: { label: string; value: string }) {
  return (
    <Stack gap={0}>
      <Text size="xs" c="dimmed">
        {label}
      </Text>
      <Text fw={600}>{value}</Text>
    </Stack>
  )
}

function localTimeIn(timeZone: string): string | null {
  try {
    return new Intl.DateTimeFormat([], { hour: '2-digit', minute: '2-digit', timeZone }).format(new Date())
  } catch {
    return null
  }
}
