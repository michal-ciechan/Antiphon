import { UserAvatar } from '../../shared/people/UserAvatar'
import { Alert, Anchor, Badge, Button, Code, Group, Paper, Skeleton, Stack, Table, Text, Textarea } from '@mantine/core'
import { PrRef } from '../../shared/PrRef'
import { useMutation } from '@tanstack/react-query'
import { useState } from 'react'
import { TbArrowBackUp, TbCheck, TbPresentation, TbX } from 'react-icons/tb'
import { Link, useNavigate, useParams } from 'react-router'
import {
  releaseName,
  useConfirmRollback,
  useDecidePromotion,
  useDismissRollback,
  useRelease,
  type DeploymentDto,
  type HealthWatchDto,
  type PromotionDto,
  type ReleaseDto,
} from '../../api/afterMerge'
import { deckApi } from '../review/deck/deckApi'
import { StageStrip } from '../flows/StageStrip'

const STATUS_COLOR: Record<string, string> = {
  succeeded: 'success',
  passed: 'success',
  done: 'success',
  failed: 'danger',
  regressed: 'danger',
  running: 'active',
  queued: 'active',
  deploying: 'active',
  watching: 'active',
  waiting: 'orange',
  proposed: 'orange',
  requested: 'orange',
}

function StatusBadge({ status }: { status: string }) {
  return (
    <Badge size="sm" variant="light" color={STATUS_COLOR[status] ?? 'gray'}>
      {status}
    </Badge>
  )
}

function when(at: string | null | undefined): string {
  return at ? new Date(at).toLocaleString() : ''
}

/** GitHub #239: the release explainer deck for the range previous release..this one (the existing multi-PR deck). */
function DeckButton({ release }: { release: ReleaseDto }) {
  const navigate = useNavigate()
  const make = useMutation({
    mutationFn: () =>
      deckApi.multi(release.deckRunId!, { kind: 'release-range', fromRef: release.deckFromRef, toRef: release.deckToRef }),
    onSuccess: (opened) => void navigate(`/reviews/${opened.deck.runId}/decks/${opened.deck.id}`),
  })
  if (!release.deckRunId || !release.deckFromRef) return null
  return (
    <Stack gap={4}>
      <Button size="xs" variant="light" leftSection={<TbPresentation size={14} />} loading={make.isPending} onClick={() => make.mutate()}
        data-testid="release-deck">
        Release deck
      </Button>
      {make.error && (
        <Text size="xs" c="danger.7">
          {make.error.message}
        </Text>
      )}
    </Stack>
  )
}

function PromotionPanel({ promotion }: { promotion: PromotionDto }) {
  const decide = useDecidePromotion()
  const [note, setNote] = useState('')
  return (
    <Paper withBorder p="sm" data-testid="release-promotion">
      <Stack gap="xs">
        <Group gap="xs">
          <Text fw={600}>
            Promotion from {promotion.fromEnvironment} to {promotion.environment}
          </Text>
          <StatusBadge status={promotion.state} />
        </Group>
        <Text size="sm" c="dimmed">
          Approvers:{' '}
          {promotion.approvers.length === 0
            ? 'none'
            : promotion.approvers.map((a) => <UserAvatar key={a} login={a} size="xs" />)}
          {promotion.decidedBy && (
            <>
              {' · decided by '}
              <UserAvatar login={promotion.decidedBy} size="xs" />
            </>
          )}
          {promotion.soakUntil ? ` · ${promotion.soaked ? 'soak done' : `soaking until ${when(promotion.soakUntil)}`}` : ''}
        </Text>
        <Group gap={6}>
          {promotion.checks.length === 0 && (
            <Text size="sm" c="dimmed">
              No required checks.
            </Text>
          )}
          {promotion.checks.map((c) => (
            <Badge key={c.name} size="sm" variant="light" color={STATUS_COLOR[c.state] ?? 'gray'}>
              {c.name}: {c.state}
            </Badge>
          ))}
        </Group>
        {promotion.state === 'waiting' && (
          <>
            {!promotion.ready && <Alert color="orange" variant="light">Not ready: {promotion.notReadyReason}</Alert>}
            <Textarea size="xs" placeholder="Note (optional)" value={note} onChange={(e) => setNote(e.currentTarget.value)} autosize minRows={1} />
            <Group gap="xs">
              <Button size="xs" leftSection={<TbCheck size={14} />} disabled={!promotion.ready} loading={decide.isPending}
                onClick={() => decide.mutate({ id: promotion.id, decision: 'approve', note })}>
                Promote
              </Button>
              <Button size="xs" variant="default" leftSection={<TbX size={14} />} loading={decide.isPending}
                onClick={() => decide.mutate({ id: promotion.id, decision: 'reject', note })}>
                Reject
              </Button>
            </Group>
            {decide.error && (
              <Text size="xs" c="danger.7">
                {decide.error.message}
              </Text>
            )}
          </>
        )}
      </Stack>
    </Paper>
  )
}

function HealthPanel({ health }: { health: HealthWatchDto }) {
  const confirm = useConfirmRollback()
  const dismiss = useDismissRollback()
  const open = health.state === 'regressed' && (health.rollbackState === 'proposed' || health.rollbackState === null)
  return (
    <Paper withBorder p="sm" data-testid="release-health">
      <Stack gap="xs">
        <Group gap="xs">
          <Text fw={600}>Health</Text>
          <StatusBadge status={health.state} />
          {health.rollbackState && <StatusBadge status={`rollback ${health.rollbackState}`} />}
        </Group>
        <Text size="sm" c="dimmed">
          {health.url} · expect {health.expectStatus}
          {health.expectText ? ` containing "${health.expectText}"` : ''} · watched until {when(health.until)} · {health.probes} probes, {health.failures} failed
        </Text>
        {health.evidence.length > 0 && (
          <Table fz="xs" withRowBorders={false}>
            <Table.Tbody>
              {health.evidence.slice(-5).map((e) => (
                <Table.Tr key={e.at}>
                  <Table.Td>{when(e.at)}</Table.Td>
                  <Table.Td>{e.status ?? 'no answer'}</Table.Td>
                  <Table.Td>{e.error}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        )}
        {open && (
          <Group gap="xs">
            {health.rollbackState === 'proposed' && health.previousSha && (
              <Button size="xs" color="danger" leftSection={<TbArrowBackUp size={14} />} loading={confirm.isPending}
                onClick={() => confirm.mutate({ watchId: health.id })} data-testid="release-rollback">
                Roll back to {releaseName(health.previousSha, health.previousRelease)}
              </Button>
            )}
            <Button size="xs" variant="default" loading={dismiss.isPending} onClick={() => dismiss.mutate({ watchId: health.id })}>
              Dismiss
            </Button>
          </Group>
        )}
        {(confirm.error ?? dismiss.error) && (
          <Text size="xs" c="danger.7">
            {(confirm.error ?? dismiss.error)!.message}
          </Text>
        )}
        {confirm.data && <Text size="xs">{confirm.data.message}</Text>}
      </Stack>
    </Paper>
  )
}

function DeploymentLine({ deployment }: { deployment: DeploymentDto }) {
  return (
    <Group gap="xs" wrap="wrap">
      <StatusBadge status={deployment.status} />
      <Text size="sm">
        {deployment.isRollback ? 'Rollback to ' : ''}
        {releaseName(deployment.sha, deployment.release)} by {deployment.deployer}
        {deployment.startedBy ? ` (${deployment.startedBy})` : ''} · {deployment.source} · {when(deployment.finishedAt ?? deployment.startedAt ?? deployment.createdAt)}
      </Text>
      {deployment.url && (
        <Anchor href={deployment.url} target="_blank" size="sm">
          open
        </Anchor>
      )}
      {deployment.logUrl && (
        <Anchor href={deployment.logUrl} target="_blank" size="sm">
          log
        </Anchor>
      )}
    </Group>
  )
}

/**
 * GitHub #239: a release page at `/releases/:id` (a deployment). The changes that first reached the environment with it, each with its
 * strip; its checks, health and rollback; the promotion that brought it in; and the release explainer deck for previous..this.
 */
export function ReleasePage() {
  const { id } = useParams()
  const query = useRelease(id ?? null)
  const release = query.data
  if (query.isLoading) return <Skeleton h={300} />
  if (query.error || !release)
    return (
      <Alert color="danger" title="Release">
        {query.error?.message ?? 'Not found.'}
      </Alert>
    )
  const d = release.deployment
  return (
    <Stack gap="md" maw={1200} mx="auto" data-testid="release-page">
      <Group justify="space-between" align="flex-start" wrap="wrap">
        <Stack gap={2}>
          <Text fw={700} size="xl">
            {release.environment.label}: {releaseName(d.sha, d.release)}
          </Text>
          <Text size="sm" c="dimmed">
            {d.repo} · <Code>{d.sha.slice(0, 12)}</Code>
            {release.previous ? ` · previous ${releaseName(release.previous.sha, release.previous.release)}` : ''}
          </Text>
          <DeploymentLine deployment={d} />
          {d.note && (
            <Text size="sm" c={d.status === 'failed' ? 'danger.7' : 'dimmed'}>
              {d.note}
            </Text>
          )}
        </Stack>
        <DeckButton release={release} />
      </Group>
      {d.log && (
        <Paper withBorder p="xs">
          <Text size="xs" fw={600} mb={4}>
            Deploy log (last lines)
          </Text>
          <Code block>{d.log}</Code>
        </Paper>
      )}
      {release.promotion && <PromotionPanel promotion={release.promotion} />}
      {release.health && <HealthPanel health={release.health} />}
      <Paper withBorder p="sm">
        <Stack gap="xs">
          <Text fw={600}>Checks on this SHA</Text>
          {release.testRuns.length === 0 ? (
            <Text size="sm" c="dimmed">
              No test runs reported.
            </Text>
          ) : (
            release.testRuns.map((t) => (
              <Group key={t.id} gap="xs">
                <StatusBadge status={t.status} />
                <Text size="sm">
                  {t.name}: {t.passed} passed, {t.failed} failed{t.skipped ? `, ${t.skipped} skipped` : ''} · {t.source}
                </Text>
                {t.url && (
                  <Anchor href={t.url} target="_blank" size="sm">
                    open
                  </Anchor>
                )}
              </Group>
            ))
          )}
        </Stack>
      </Paper>
      <Paper withBorder p="sm" data-testid="release-changes">
        <Stack gap="sm">
          <Text fw={600}>Changes ({release.changes.length})</Text>
          {release.changes.length === 0 && (
            <Text size="sm" c="dimmed">
              No merged change Antiphon tracked arrived with this release.
            </Text>
          )}
          {release.changes.map((c) => (
            <Stack key={`${c.repo}#${c.prNumber}`} gap={4}>
              <Group gap="xs">
                <PrRef repo={c.repo} number={c.prNumber} url={c.url} full size="sm" dimmed={false} />
                <Anchor component={Link} to={c.link} fw={600} size="sm">
                  {c.title}
                </Anchor>
                {c.author && <UserAvatar login={c.author} size="xs" />}
                <StatusBadge status={c.state} />
              </Group>
              {c.strip && <StageStrip strip={c.strip} compact />}
            </Stack>
          ))}
        </Stack>
      </Paper>
    </Stack>
  )
}
