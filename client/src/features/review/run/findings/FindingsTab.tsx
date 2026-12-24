import { Box, Button, Group, Paper, Stack, Text } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { notifications } from '@mantine/notifications'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import type { ReviewFindingDto, ReviewRunDetailDto, ReviewViewerDto } from '../../../../api/reviewEngine'
import { useSetUrlParam } from '../../../../shared/useUrlState'
import { useByoaSelection } from '../../../byoa/byoaContext'
import { findingSelection } from '../../../byoa/pageContexts'
import { personLabel } from '../../reviewFormat'
import { useRespondToFindings } from '../../useReview'
import { lastDecidedGate, openGate } from '../gateRules'
import { DecisionBox } from './DecisionBox'
import { toResponses, type Draft, type Drafts } from './drafts'
import { FindingDetail } from './FindingDetail'
import { FindingList, type ListRole } from './FindingList'
import { FIX_BUCKETS, fixBucket, fixCounts, type FixBucket } from './fixStatus'
import { groupByMeaning } from './meaningGroups'
import { isUnsettled, listedDisputes, type Ruling, type Rulings } from './rulings'
import { ShadowFindings } from './ShadowFindings'
import { SubmitBar } from './SubmitBar'
import { ThrownAway } from './ThrownAway'
import { WhyStrip } from './WhyStrip'

/**
 * The Findings tab: findings by what they mean, each ruled on in its row, with the overall decision above the list and why a person is asked
 * in one row on top. Drafts collect across findings and post together. `initialFindingKey` (the page's `?finding=`) selects that finding and
 * scrolls to it once. GitHub #265: selecting a finding writes its key back to `?finding=`, so a reload or a copied link shows the same one.
 */
export function FindingsTab({ run, findings, viewer, now, initialFindingKey = null }: {
  run: ReviewRunDetailDto
  findings: ReviewFindingDto[]
  viewer: ReviewViewerDto
  now: number
  initialFindingKey?: string | null
}) {
  const wide = useMediaQuery('(min-width: 1200px)', true)
  const phone = useMediaQuery('(max-width: 48em)', false)
  const [drafts, setDrafts] = useState<Drafts>({})
  const [rulings, setRulings] = useState<Rulings>({})
  const [linked] = useState(() => findings.find((f) => f.key === initialFindingKey) ?? null)
  const [selectedId, setSelectedId] = useState<string | null>(linked?.id ?? null)
  const listRef = useRef<HTMLDivElement>(null)
  useEffect(() => {
    if (linked) listRef.current?.querySelector(`[data-testid="review-finding-${linked.key}"]`)?.scrollIntoView({ block: 'center' })
  }, [linked])
  const setUrlParam = useSetUrlParam()
  const respond = useRespondToFindings(run.id)
  const hostless = run.subject.host === 'Local'
  const [fixFilter, setFixFilter] = useState<FixBucket | null>(null)
  const checked = findings.some((f) => f.fixCheck)
  const counts = useMemo(() => fixCounts(findings), [findings])
  const shown = useMemo(() => (fixFilter ? findings.filter((f) => fixBucket(f) === fixFilter) : findings), [findings, fixFilter])
  const { groups, answered } = useMemo(() => groupByMeaning(shown, hostless), [shown, hostless])
  const chosen = findings.find((f) => f.id === selectedId)
  // On a phone the open finding pushes the list down, so nothing is open until somebody taps.
  const selected = chosen ?? (phone ? undefined : (groups[0]?.items[0] ?? answered[0]))
  useByoaSelection(selected ? findingSelection(selected, run.id) : null)
  const gate = openGate(run) ?? lastDecidedGate(run)
  const isAuthor = viewer.login === run.subject.authorLogin
  const role: ListRole = gate && gate.status !== 'Done' && gate.viewerCanDecide ? 'decider' : isAuthor ? 'author' : 'reader'
  const viewerName = personLabel(viewer.login, viewer.displayName)
  const hostLabel = run.subject.host === 'GitHub' ? 'GitHub' : 'the code host'
  const setDraft = useCallback((id: string, d: Draft | undefined) => setDrafts((prev) => ({ ...prev, [id]: d })), [])
  const rule = (f: ReviewFindingDto, r: Ruling | undefined) => setRulings((prev) => ({ ...prev, [f.id]: r }))
  // Ruling on the open finding in the list folds its row away, so the next one opens.
  const ruleInList = (f: ReviewFindingDto, r: Ruling | undefined) => {
    rule(f, r)
    if (!r || selected?.id !== f.id) return
    const next = groups.flatMap((g) => g.items).find((x) => x.id !== f.id && !rulings[x.id])
    if (next) setSelectedId(phone ? null : next.id)
  }
  const select = (id: string) => {
    const closing = phone && id === selectedId
    setSelectedId(closing ? null : id)
    const key = findings.find((f) => f.id === id)?.key
    if (key && !closing) setUrlParam('finding', key)
  }

  const submit = () =>
    respond.mutate(toResponses(drafts), {
      onSuccess: (result) => {
        setDrafts({})
        const replies = `${result.items.length} ${result.items.length === 1 ? 'reply' : 'replies'}`
        notifications.show({
          color: 'success',
          title: hostless ? `Saved ${replies}` : `Posted ${replies}`,
          message: hostless ? 'Kept in Antiphon: this review has no pull request to post to.'
            : `Saved in Antiphon; syncing to ${hostLabel} as one review signed by ${viewerName}.`,
        })
      },
    })

  const detail = (f: ReviewFindingDto) => (
    <FindingDetail finding={f} subject={run.subject} draft={drafts[f.id]} onDraft={(d) => setDraft(f.id, d)} actorName={viewerName}
      isAuthor={isAuthor} now={now}
      ruling={role === 'decider' && isUnsettled(f) ? { value: rulings[f.id], set: (r) => rule(f, r) } : undefined} />
  )
  const list = (
    <FindingList groups={groups} answered={answered} selectedId={selected?.id ?? null} onSelect={select} host={run.subject.host}
      role={role} rulings={rulings} settles={gate ? listedDisputes(gate, findings) : undefined}
      onRule={ruleInList} drafts={drafts} onDraft={setDraft} footer={<ThrownAway runId={run.id} />}
      detail={phone ? detail : undefined} />
  )
  const decision = gate && (
    <DecisionBox key={gate.id} run={run} gate={gate} findings={findings} viewer={viewer} rulings={rulings} onSent={() => setRulings({})}
      now={now} phone={phone} />
  )
  const columns = !wide ? 'minmax(0, 1fr)' : '380px minmax(0, 1fr)'
  return (
    <Stack gap="sm">
      {checked && (
        <Group gap={6} wrap="wrap" data-testid="review-fix-counts">
          <Text size="xs" c="dimmed">Fix check:</Text>
          {FIX_BUCKETS.map(({ bucket, label, color }) => (
            <Button key={bucket} size="compact-xs" color={color} variant={fixFilter === bucket ? 'filled' : 'light'}
              disabled={counts[bucket] === 0 && fixFilter !== bucket}
              onClick={() => setFixFilter((current) => (current === bucket ? null : bucket))} data-testid={`review-fix-filter-${bucket}`}>
              {label} {counts[bucket]}
            </Button>
          ))}
        </Group>
      )}
      <WhyStrip run={run} gate={gate} />
      <Box style={{ display: 'grid', gridTemplateColumns: columns, gap: 12, alignItems: 'start' }}>
        <Stack gap="sm" ref={listRef}>
          {!phone && decision}
          {list}
          {phone && <Box style={Object.values(drafts).some(Boolean) ? undefined
            : { position: 'sticky', bottom: 0, zIndex: 4, boxShadow: '0 -6px 16px rgba(0,0,0,0.5)' }}>{decision}</Box>}
        </Stack>
        {!phone && (
          <Paper withBorder radius="md" p="sm">
            {selected ? detail(selected) : <Text size="sm" c="dimmed">No findings yet. They appear here after the round publishes.</Text>}
          </Paper>
        )}
      </Box>
      <ShadowFindings run={run} />
      <SubmitBar drafts={drafts} findings={findings} actorName={viewerName} hostLabel={hostLabel} hostless={hostless}
        submitting={respond.isPending} onSubmit={submit}
        onDiscard={() => setDrafts({})} />
    </Stack>
  )
}
