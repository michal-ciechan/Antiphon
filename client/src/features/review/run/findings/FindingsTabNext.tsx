import { Badge, Box, Button, Group, Paper, Stack, Text } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { notifications } from '@mantine/notifications'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import type { ReviewFindingDto, ReviewRunDetailDto, ReviewViewerDto } from '../../../../api/reviewEngine'
import { useSuggestion } from '../../../../shared/suggestions'
import { useSetUrlParam } from '../../../../shared/useUrlState'
import { useByoaSelection } from '../../../byoa/byoaContext'
import { findingSelection } from '../../../byoa/pageContexts'
import { BlastPanel } from '../../components/Blast'
import { SectionLabel } from '../../components/SectionLabel'
import { personLabel } from '../../reviewFormat'
import { useRespondToFindings } from '../../useReview'
import { GatePanel } from '../GatePanel'
import { lastDecidedGate, openGate } from '../gateRules'
import { DecisionBox } from './DecisionBox'
import { toResponses, type Draft, type Drafts } from './drafts'
import { DroppedFindings } from './DroppedFindings'
import { FindingDetail } from './FindingDetail'
import { FindingListNext, type ListRole } from './FindingListNext'
import { FIX_BUCKETS, fixBucket, fixCounts, type FixBucket } from './fixStatus'
import { groupAsToday, groupByMeaning } from './meaningGroups'
import { isUnsettled, type Ruling, type Rulings } from './rulings'
import { ShadowFindings } from './ShadowFindings'
import { SubmitBar } from './SubmitBar'
import { ThrownAway } from './ThrownAway'
import { WhyStrip } from './WhyStrip'

/**
 * The Findings tab with `findings-groups` (findings by what they mean), `decide-in-list` (each finding is ruled on in its row, the overall
 * decision sits above the list, and the old right column becomes one row on top), or both.
 */
export function FindingsTabNext({ run, findings, viewer, now, initialFindingKey = null }: {
  run: ReviewRunDetailDto
  findings: ReviewFindingDto[]
  viewer: ReviewViewerDto
  now: number
  initialFindingKey?: string | null
}) {
  const byMeaning = useSuggestion('findings-groups')
  const inList = useSuggestion('decide-in-list')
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
  const { groups, answered } = useMemo(() => (byMeaning ? groupByMeaning : groupAsToday)(shown, hostless), [byMeaning, shown, hostless])
  const chosen = findings.find((f) => f.id === selectedId)
  // On a phone the open finding pushes the list down, so nothing is open until somebody taps.
  const selected = chosen ?? (phone ? undefined : (groups[0]?.items[0] ?? answered[0]))
  useByoaSelection(selected ? findingSelection(selected, run.id) : null)
  const gate = openGate(run) ?? lastDecidedGate(run)
  const isAuthor = viewer.login === run.subject.authorLogin
  const role: ListRole = !inList ? 'reader'
    : gate && gate.status !== 'Done' && gate.viewerCanDecide ? 'decider' : isAuthor ? 'author' : 'reader'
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
    <FindingListNext groups={groups} answered={answered} selectedId={selected?.id ?? null} onSelect={select} host={run.subject.host}
      role={role} rulings={rulings}
      onRule={ruleInList} drafts={drafts} onDraft={setDraft} footer={byMeaning ? <ThrownAway runId={run.id} /> : undefined}
        detail={phone ? detail : undefined} />
  )
  const decision = gate && (
    <DecisionBox key={gate.id} run={run} gate={gate} findings={findings} viewer={viewer} rulings={rulings} onSent={() => setRulings({})}
      now={now} phone={phone} />
  )
  const side = (
    <Stack gap="sm">
      {gate ? <GatePanel key={gate.id} run={run} gate={gate} findings={findings} viewer={viewer} now={now} /> : (
        <Paper withBorder p="xs" radius="md"><SectionLabel>Gate</SectionLabel><Text size="xs" c="dimmed">No gate is open on this run.</Text>
        </Paper>
      )}
      <Paper withBorder p="xs" radius="md">
        <SectionLabel>Blast radius</SectionLabel>
        {run.blastRadius ? <BlastPanel blast={run.blastRadius} /> : <Text size="xs" c="dimmed">Not categorised yet.</Text>}
        {run.categories.length > 0 && (
          <Group gap={4} mt={6}>{run.categories.map((c) => <Badge key={c} size="xs" variant="light" color="gray" tt="none">{c}</Badge>)}
          </Group>
        )}
      </Paper>
    </Stack>
  )
  const columns = !wide ? 'minmax(0, 1fr)' : inList ? '380px minmax(0, 1fr)' : 'minmax(280px, 340px) minmax(0, 1fr) minmax(260px, 300px)'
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
      {inList && <WhyStrip run={run} gate={gate} />}
      <Box style={{ display: 'grid', gridTemplateColumns: columns, gap: 12, alignItems: 'start' }}>
        <Stack gap="sm" ref={listRef}>
          {inList && !phone && decision}
          {list}
          {inList && phone && <Box style={Object.values(drafts).some(Boolean) ? undefined
            : { position: 'sticky', bottom: 0, zIndex: 4, boxShadow: '0 -6px 16px rgba(0,0,0,0.5)' }}>{decision}</Box>}
        </Stack>
        {!phone && (
          <Paper withBorder radius="md" p="sm">
            {selected ? detail(selected) : <Text size="sm" c="dimmed">No findings yet. They appear here after the round publishes.</Text>}
          </Paper>
        )}
        {!inList && side}
      </Box>
      {!byMeaning && <DroppedFindings runId={run.id} />}
      <ShadowFindings run={run} />
      <SubmitBar drafts={drafts} findings={findings} actorName={viewerName} hostLabel={hostLabel} hostless={hostless}
        submitting={respond.isPending} onSubmit={submit}
        onDiscard={() => setDrafts({})} />
    </Stack>
  )
}
