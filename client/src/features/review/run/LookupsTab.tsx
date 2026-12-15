import { Accordion, Alert, Badge, Code, Group, SegmentedControl, Skeleton, Stack, Switch, Table, Text, Tooltip } from '@mantine/core'
import { useState } from 'react'
import { getApiErrorMessage } from '../../../api/client'
import type { ContextLookupDto, ContextLookupKind, ContextLookupsDto, ContextPrefetchDto, ContextRepeatDto } from '../../../api/reviewEngine'
import { useContextLookups } from '../useReview'

const KIND_LABEL: Record<ContextLookupKind, string> = { held: 'held by the pack', changed: 'changed, diff not in pack', unchanged: 'unchanged file' }
const KIND_COLOR: Record<ContextLookupKind, string> = { held: 'green', changed: 'orange', unchanged: 'gray' }

/** What a call looked up: a file (with its lines), or a pattern in a directory with its filter. */
export function lookupTarget(l: Pick<ContextLookupDto, 'tool' | 'path' | 'searchPath' | 'pattern' | 'glob'> & { lineStart?: number | null; lineEnd?: number | null }) {
  if (l.tool === 'read') {
    const lines = l.lineStart != null ? `:${l.lineStart}${l.lineEnd != null ? (l.lineEnd === l.lineStart ? '' : `-${l.lineEnd}`) : '-'}` : ''
    return `${l.path ?? ''}${lines}`
  }
  const where = l.path ?? l.searchPath
  return [l.pattern ? `"${l.pattern}"` : '(any)', where ? `in ${where}` : 'in the repo', l.glob ? `[${l.glob}]` : ''].filter(Boolean).join(' ')
}

function KindBadge({ kind }: { kind: ContextLookupKind | null }) {
  if (!kind) return <Text size="xs" c="dimmed">search</Text>
  return (
    <Badge size="xs" variant="light" color={KIND_COLOR[kind]}>
      {KIND_LABEL[kind]}
    </Badge>
  )
}

function Files({ files }: { files: string[] }) {
  if (files.length === 0) return null
  return (
    <Tooltip label={<Stack gap={0}>{files.map((f) => <Text key={f} size="xs">{f}</Text>)}</Stack>} withArrow multiline>
      <Text size="xs" c="dimmed" span>
        {files.length} {files.length === 1 ? 'file' : 'files'}
      </Text>
    </Tooltip>
  )
}

function Repeats({ repeats }: { repeats: ContextRepeatDto[] }) {
  if (repeats.length === 0) return <Text size="sm" c="dimmed">No group repeated another group's lookup.</Text>
  return (
    <Table striped withTableBorder fz="xs" aria-label="Lookups more than one group made">
      <Table.Thead>
        <Table.Tr>
          <Table.Th>Tool</Table.Th>
          <Table.Th>Lookup</Table.Th>
          <Table.Th>Kind</Table.Th>
          <Table.Th>Groups</Table.Th>
          <Table.Th>Calls</Table.Th>
        </Table.Tr>
      </Table.Thead>
      <Table.Tbody>
        {repeats.map((r) => (
          <Table.Tr key={`${r.tool}|${r.path}|${r.searchPath}|${r.pattern}|${r.glob}`}>
            <Table.Td>{r.tool}</Table.Td>
            <Table.Td><Code>{lookupTarget(r)}</Code></Table.Td>
            <Table.Td><KindBadge kind={r.kind} /></Table.Td>
            <Table.Td>{r.groups.join(', ')}</Table.Td>
            <Table.Td>{r.calls}</Table.Td>
          </Table.Tr>
        ))}
      </Table.Tbody>
    </Table>
  )
}

/** GitHub #275: what the group did with a prefetched file. */
export function prefetchOutcome(p: Pick<ContextPrefetchDto, 'opened' | 'cited'>) {
  if (p.opened && p.cited) return 'opened and cited'
  if (p.cited) return 'cited in a finding'
  if (p.opened) return 'opened'
  return 'ignored'
}

function Prefetched({ group, items }: { group: string; items: ContextPrefetchDto[] }) {
  return (
    <Table fz="xs" aria-label={`Prefetched for ${group}`} mb="sm">
      <Table.Thead>
        <Table.Tr>
          <Table.Th>Prefetched file</Table.Th>
          <Table.Th>Where</Table.Th>
          <Table.Th>Held</Table.Th>
          <Table.Th>Why</Table.Th>
          <Table.Th>Used</Table.Th>
        </Table.Tr>
      </Table.Thead>
      <Table.Tbody>
        {items.map((p) => (
          <Table.Tr key={p.path}>
            <Table.Td><Code>{p.path}</Code></Table.Td>
            <Table.Td>{p.placement === 'shared' ? 'shared section' : 'group tail'}</Table.Td>
            <Table.Td>{p.decision} ({p.tokens} tokens)</Table.Td>
            <Table.Td><Text size="xs">{p.by}: {p.reason}</Text></Table.Td>
            <Table.Td>
              <Badge size="xs" variant="light" color={p.used ? 'green' : 'gray'}>{prefetchOutcome(p)}</Badge>
            </Table.Td>
          </Table.Tr>
        ))}
      </Table.Tbody>
    </Table>
  )
}

/** The summary line for a run's lookups. */
export function lookupSummary(s: ContextLookupsDto['summary']) {
  const missed = s.changedReads + s.unchangedReads
  return `${s.lookups} lookups: ${s.reads} reads (${s.heldReads} held by the pack, ${missed} not: ${s.changedReads} changed, ${s.unchangedReads} unchanged), `
    + `${s.greps} greps, ${s.globs} globs; ${s.repeated} repeated another group's lookup`
    + (s.prefetched ? `; prefetched ${s.prefetched} files, ${s.prefetchUsed ?? 0} used` : '')
}

/**
 * GitHub #274: every lookup the run's reviewers made beyond (or within) their packs, per iteration and group in call order, with the
 * lookups more than one group made. Read only while the tab is open.
 */
export function LookupsTab({ runId }: { runId: string }) {
  const lookups = useContextLookups(runId, true)
  const [outsideOnly, setOutsideOnly] = useState(true)
  const [picked, setPicked] = useState<string | null>(null)
  if (lookups.isLoading) return <Skeleton h={120} radius="sm" />
  if (lookups.error || !lookups.data)
    return <Alert color="red" title="Could not load the reviewers' lookups">{getApiErrorMessage(lookups.error, 'GET context-reads failed')}</Alert>
  const data = lookups.data
  if (data.iterations.length === 0)
    return <Text size="sm" c="dimmed">No lookups recorded: the run kept no reviewer transcripts, or its reviewers have not finished.</Text>
  const iterations = data.iterations.map((i) => i.iteration.toString())
  const chosen = data.iterations.find((i) => i.iteration.toString() === picked) ?? data.iterations[data.iterations.length - 1]
  const shown = (items: ContextLookupDto[]) => (outsideOnly ? items.filter((i) => i.outsidePack) : items)
  return (
    <Stack gap="sm">
      <Text size="sm">{lookupSummary(data.summary)}</Text>
      <Group gap="md">
        {iterations.length > 1 && (
          <SegmentedControl size="xs" data={iterations.map((i) => ({ value: i, label: `Iteration ${i}` }))} value={chosen.iteration.toString()} onChange={setPicked} />
        )}
        <Switch size="xs" label="Only lookups outside the pack" checked={outsideOnly} onChange={(e) => setOutsideOnly(e.currentTarget.checked)} />
      </Group>
      <Text fw={600} size="sm">Repeated across groups</Text>
      <Repeats repeats={chosen.repeats} />
      <Accordion multiple variant="separated" defaultValue={chosen.groups.map((g) => g.group)}>
        {chosen.groups.map((g) => (
          <Accordion.Item key={g.group} value={g.group}>
            <Accordion.Control>
              <Group gap="xs">
                <Text fw={600} size="sm">{g.group}</Text>
                <Text size="xs" c="dimmed">
                  {g.lookups} lookups, {g.outsidePack} outside the pack, {g.turns} {g.turns === 1 ? 'turn' : 'turns'}
                  {g.prefetched && g.prefetched.length > 0 ? `; ${g.prefetched.length} prefetched, ${g.prefetched.filter((p) => p.used).length} used` : ''}
                </Text>
              </Group>
            </Accordion.Control>
            <Accordion.Panel>
              {g.prefetched && g.prefetched.length > 0 && <Prefetched group={g.group} items={g.prefetched} />}
              <Table fz="xs" aria-label={`Lookups of ${g.group}`}>
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>Turn</Table.Th>
                    <Table.Th>Tool</Table.Th>
                    <Table.Th>Lookup</Table.Th>
                    <Table.Th>Kind</Table.Th>
                    <Table.Th>Found</Table.Th>
                    <Table.Th>Also by</Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {shown(g.items).map((l) => (
                    <Table.Tr key={l.sequence}>
                      <Table.Td>{l.part > 0 ? `${l.part + 1}.${l.turn}` : l.turn}</Table.Td>
                      <Table.Td>{l.tool}</Table.Td>
                      <Table.Td><Code>{lookupTarget(l)}</Code></Table.Td>
                      <Table.Td><KindBadge kind={l.kind} /></Table.Td>
                      <Table.Td><Files files={l.files} /></Table.Td>
                      <Table.Td>{l.alsoBy.join(', ')}</Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            </Accordion.Panel>
          </Accordion.Item>
        ))}
      </Accordion>
    </Stack>
  )
}
