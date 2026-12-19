import { Anchor, Badge, Group, List, Paper, Stack, Table, Text, Title, UnstyledButton } from '@mantine/core'
import { checkedPrUrl, prLabel } from '../../../shared/prLinks'
import hljs from 'highlight.js/lib/common'
import 'highlight.js/styles/github-dark.css'
import { useState, type ReactNode } from 'react'
import type { DeckBlock, DeckFile, DeckHunk, DeckLabel, DeckPr, DeckPrRow, DeckRef, DeckTestRow, DeckText, DeckTotals } from './deckApi'
import { deckFileUrl, deckRefUrl } from './deckLinks'

/** What every block reads besides itself: the PR (for links), the files by path and the hunks by id. */
export interface DeckContext {
  pr: DeckPr
  files: ReadonlyMap<string, DeckFile>
  hunks: ReadonlyMap<string, DeckHunk>
  /** GitHub #219: a deck over several pull requests: each one at its pinned head, so a reference links into its own repo. */
  prs?: readonly DeckPr[] | null
  /** GitHub #219: the member PRs pushed since the deck pinned them (`owner/name#12`, lower case). */
  moved?: ReadonlySet<string>
  /** GitHub #315: the address a screenshot block is shown from (the deck's image route). */
  imageUrl?: (id: string) => string
}

const LABEL_COLOR: Record<DeckLabel, string> = { verified: 'teal', documented: 'yellow', inferred: 'grape', missing: 'red', check: 'blue' }

/** GitHub #221: where a claim comes from: verified, documented (PR body only), inferred or missing. */
export function ProvenanceLabel({ label }: { label: DeckLabel }) {
  return (
    <Badge component="span" size="xs" variant="outline" color={LABEL_COLOR[label] ?? 'gray'} tt="none" ml={6} data-testid={`label-${label}`}>
      {label}
    </Badge>
  )
}

export function Prose({ text, size = 'sm' }: { text: DeckText; size?: string }) {
  return (
    <Text size={size} component="span">
      {text.text}
      <ProvenanceLabel label={text.label} />
    </Text>
  )
}

/** A file:line reference linked to the code host: the diff anchor inside the diff, the file at the head SHA outside it. */
export function RefLink({ refTo, ctx }: { refTo: DeckRef; ctx: DeckContext }) {
  const url = deckRefUrl(ctx.pr, ctx.files, refTo, ctx.prs)
  const label = `${refTo.repo ? `${refTo.repo} ` : ''}${refTo.path}:${refTo.line}`
  return url ? (
    <Anchor href={url} target="_blank" rel="noreferrer" size="xs" ff="monospace" data-in-diff={refTo.inDiff} data-repo={refTo.repo ?? undefined} data-testid="deck-ref">
      {label}
    </Anchor>
  ) : (
    <Text size="xs" ff="monospace" component="span">
      {label}
    </Text>
  )
}

const RISK_COLOR = { low: 'teal', medium: 'yellow', high: 'red' } as const

export function RiskBadge({ level, reason }: { level: 'low' | 'medium' | 'high'; reason?: DeckText }) {
  return (
    <Group gap={6} wrap="nowrap" data-testid="risk-badge">
      <Badge color={RISK_COLOR[level]} variant="filled">
        {level} risk
      </Badge>
      {reason && <Prose text={reason} size="xs" />}
    </Group>
  )
}

function Totals({ totals }: { totals: DeckTotals }) {
  return (
    <Group gap="md" data-testid="deck-totals">
      <Text size="sm">
        Production{' '}
        <Text span c="teal">
          +{totals.productionAdded}
        </Text>{' '}
        <Text span c="red">
          -{totals.productionRemoved}
        </Text>
      </Text>
      <Text size="sm">
        Tests{' '}
        <Text span c="teal">
          +{totals.testAdded}
        </Text>{' '}
        <Text span c="red">
          -{totals.testRemoved}
        </Text>
      </Text>
      <Text size="sm" c="dimmed">
        {totals.files} files
      </Text>
    </Group>
  )
}

export function ChangeSummary({ block }: { block: Extract<DeckBlock, { type: 'summary' }> }) {
  return (
    <Stack gap="xs">
      <Title order={4}>
        <Prose text={block.headline} size="lg" />
      </Title>
      <Prose text={block.why} />
      {block.points.length > 0 && (
        <List size="sm" spacing={4}>
          {block.points.map((p, i) => (
            <List.Item key={i}>
              <Prose text={p} />
            </List.Item>
          ))}
        </List>
      )}
      <Totals totals={block.totals} />
      <RiskBadge level={block.risk.level} reason={block.risk.reason} />
    </Stack>
  )
}

export function FileList({ paths, ctx }: { paths: string[]; ctx: DeckContext }) {
  return (
    <Table fz="xs" verticalSpacing={2} data-testid="deck-files">
      <Table.Tbody>
        {paths.map((path) => {
          const file = ctx.files.get(path)
          const url = file ? deckFileUrl(ctx.pr, file, ctx.prs) : null
          return (
            <Table.Tr key={path}>
              <Table.Td ff="monospace">
                {url ? (
                  <Anchor href={url} target="_blank" rel="noreferrer" size="xs">
                    {path}
                  </Anchor>
                ) : (
                  path
                )}
                {path === ctx.pr.focusFile && (
                  <Badge size="xs" ml={6} variant="light">
                    focus
                  </Badge>
                )}
              </Table.Td>
              <Table.Td c="dimmed">{file?.kind}</Table.Td>
              <Table.Td>
                <Text span c="teal" size="xs">
                  +{file?.additions ?? 0}
                </Text>{' '}
                <Text span c="red" size="xs">
                  -{file?.deletions ?? 0}
                </Text>
              </Table.Td>
            </Table.Tr>
          )
        })}
      </Table.Tbody>
    </Table>
  )
}

const LANGUAGES: Record<string, string> = {
  cs: 'csharp', ts: 'typescript', tsx: 'typescript', js: 'javascript', jsx: 'javascript', py: 'python', go: 'go', java: 'java',
  kt: 'kotlin', rb: 'ruby', rs: 'rust', json: 'json', yml: 'yaml', yaml: 'yaml', md: 'markdown', sql: 'sql', sh: 'bash', ps1: 'powershell',
  css: 'css', html: 'xml', xml: 'xml', csproj: 'xml', cpp: 'cpp', c: 'c', h: 'c',
}

/** One line highlighted by highlight.js (its output is escaped HTML); plain text for an unknown language. */
function highlightLine(text: string, language: string | undefined): string {
  if (language && hljs.getLanguage(language)) {
    try {
      return hljs.highlight(text, { language, ignoreIllegals: true }).value
    } catch {
      // fall through to escaped text
    }
  }
  return text.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
}

/** GitHub #221: a diff hunk with old and new line numbers, highlighted by highlight.js, its added and removed lines marked. */
export function DiffHunk({
  hunk,
  ctx,
  note,
  from,
}: {
  hunk: DeckHunk | undefined
  ctx: DeckContext
  note?: DeckText | null
  /** GitHub #318: the first new-side line to show; the lines above it stay folded until opened. */
  from?: number | null
}) {
  const [unfolded, setUnfolded] = useState(false)
  if (!hunk) return <Text size="xs" c="dimmed">This hunk is not in the diff.</Text>
  const language = LANGUAGES[hunk.path.split('.').pop()?.toLowerCase() ?? '']
  const folded = !unfolded && from ? hunk.lines.findIndex((line) => line.new === from) : 0
  const lines = folded > 0 ? hunk.lines.slice(folded) : hunk.lines
  const start = folded > 0 ? from! : hunk.newStart || 1
  return (
    <Paper withBorder radius="sm" p={0} data-testid={`hunk-${hunk.id}`}>
      <Group justify="space-between" px="xs" py={4} bg="var(--mantine-color-default-hover)">
        <RefLink refTo={{ path: hunk.path, line: start, inDiff: hunk.newLines > 0, repo: hunk.repo }} ctx={ctx} />
        <Text size="xs" c="dimmed" ff="monospace">
          {hunk.header}
        </Text>
      </Group>
      {note && (
        <Text px="xs" pt={4}>
          <Prose text={note} size="xs" />
        </Text>
      )}
      {folded > 0 && (
        <UnstyledButton
          px="xs"
          py={2}
          w="100%"
          onClick={() => setUnfolded(true)}
          data-testid={`hunk-${hunk.id}-unfold`}
          style={{ fontSize: 12, opacity: 0.75, borderBottom: '1px dashed var(--mantine-color-default-border)' }}
        >
          Show {folded} line{folded === 1 ? '' : 's'} above (usings, imports and the start of the file)
        </UnstyledButton>
      )}
      <pre className="hljs" style={{ margin: 0, padding: '4px 0', fontSize: 12, overflowX: 'auto' }}>
        {lines.map((line, i) => (
          <div
            key={i}
            data-kind={line.kind}
            style={{
              background: line.kind === 'add' ? 'rgba(46,160,67,0.22)' : line.kind === 'del' ? 'rgba(248,81,73,0.22)' : undefined,
              display: 'flex',
            }}
          >
            <span style={{ width: '3.2em', textAlign: 'right', opacity: 0.55, userSelect: 'none', paddingRight: 6 }}>{line.old ?? ''}</span>
            <span style={{ width: '3.2em', textAlign: 'right', opacity: 0.55, userSelect: 'none', paddingRight: 6 }}>{line.new ?? ''}</span>
            <span style={{ width: '1.2em', userSelect: 'none' }}>{line.kind === 'add' ? '+' : line.kind === 'del' ? '-' : ' '}</span>
            <span dangerouslySetInnerHTML={{ __html: highlightLine(line.text, language) }} />
          </div>
        ))}
      </pre>
    </Paper>
  )
}

const LEVEL_COLOR: Record<string, string> = { blocker: 'red', major: 'orange', minor: 'yellow', nit: 'gray', check: 'violet', question: 'blue' }

export function QuestionCard({ block, ctx }: { block: Extract<DeckBlock, { type: 'question' }>; ctx: DeckContext }) {
  return (
    <Stack gap={4} data-testid="deck-question">
      <Group gap={6}>
        <Badge size="sm" color={LEVEL_COLOR[block.level] ?? 'gray'}>
          {block.level}
        </Badge>
        <Text size="xs" c="dimmed">
          {block.source === 'finding' ? 'verified finding' : block.source === 'check' ? `selected check ${block.checkId ?? ''}` : 'model'}
        </Text>
      </Group>
      <Prose text={block.body} />
      <Text size="sm" fw={500}>
        {block.ask}
      </Text>
      {block.refs.length > 0 && (
        <Group gap={8}>
          {block.refs.map((r, i) => (
            <RefLink key={i} refTo={r} ctx={ctx} />
          ))}
        </Group>
      )}
    </Stack>
  )
}

const STATUS_LABEL: Record<DeckTestRow['status'], DeckLabel> = { 'in-pr': 'verified', documented: 'documented', inferred: 'inferred', missing: 'missing' }

export function TestMatrix({ rows, ctx }: { rows: DeckTestRow[]; ctx: DeckContext }) {
  return (
    <Table fz="sm" data-testid="deck-tests">
      <Table.Thead>
        <Table.Tr>
          <Table.Th>Layer</Table.Th>
          <Table.Th>Status</Table.Th>
          <Table.Th>Test</Table.Th>
          <Table.Th>Where</Table.Th>
        </Table.Tr>
      </Table.Thead>
      <Table.Tbody>
        {rows.map((row, i) => (
          <Table.Tr key={i} data-status={row.status}>
            <Table.Td>{row.layer}</Table.Td>
            <Table.Td>
              <Badge size="xs" variant="outline" color={LABEL_COLOR[STATUS_LABEL[row.status]]} tt="none">
                {row.status}
              </Badge>
            </Table.Td>
            <Table.Td>
              {row.name}
              {row.ref && row.detail && row.detail !== 'test method' && (
                <Text size="xs" c="dimmed">{row.detail}</Text>
              )}
            </Table.Td>
            <Table.Td>{row.ref ? <RefLink refTo={row.ref} ctx={ctx} /> : <Text size="xs" c="dimmed">{row.detail}</Text>}</Table.Td>
          </Table.Tr>
        ))}
      </Table.Tbody>
    </Table>
  )
}

export function RolloutPlan({ steps }: { steps: DeckText[] }) {
  return (
    <List type="ordered" size="sm" spacing={6} data-testid="deck-plan">
      {steps.map((s, i) => (
        <List.Item key={i}>
          <Prose text={s} />
        </List.Item>
      ))}
    </List>
  )
}

export function InfoCard({ title, body }: { title: string; body: DeckText }) {
  return (
    <Stack gap={4}>
      <Text fw={600} size="sm">
        {title}
      </Text>
      <Text size="sm" style={{ whiteSpace: 'pre-line' }}>
        {body.text}
        <ProvenanceLabel label={body.label} />
      </Text>
    </Stack>
  )
}

const TONE_COLOR: Record<DeckPrRow['testsTone'], string> = { ok: 'teal', info: 'gray', warn: 'yellow', risk: 'red' }
const PR_RISK_COLOR: Record<DeckPrRow['risk'], string> = { low: 'teal', medium: 'yellow', high: 'red', unknown: 'gray' }

/**
 * GitHub #219: the pull requests of a deck over several: each one's link, pinned head SHA, area, risk badge, test status and (a linked
 * change) its step in the rollout. `moved` names the PRs pushed since the deck pinned them (`owner/name#12`, lower case). CARD-2537: a
 * row links its checked PR URL (`checkedPrUrl`) only.
 */
export function PrTable({ title, rows, moved }: { title?: string | null; rows: DeckPrRow[]; moved?: ReadonlySet<string> }) {
  return (
    <Stack gap={4} data-testid="deck-prs">
      {title && (
        <Text fw={600} size="sm">
          {title}
        </Text>
      )}
      <Table fz="xs" verticalSpacing={2}>
        <Table.Tbody>
          {rows.map((row) => {
            const label = prLabel(row.repo, row.number, false)
            const isMoved = moved?.has(label.toLowerCase()) ?? false
            const url = checkedPrUrl(row.repo, row.number, row.url)
            return (
              <Table.Tr key={label} data-testid="deck-pr-row">
                <Table.Td>
                  {url ? (
                    <Anchor href={url} target="_blank" rel="noreferrer" size="xs">
                      {label}
                    </Anchor>
                  ) : (
                    label
                  )}{' '}
                  <Text span size="xs" c="dimmed">
                    {row.title}
                  </Text>
                  {row.step && (
                    <Text size="xs" c="dimmed">
                      {row.step}
                    </Text>
                  )}
                </Table.Td>
                <Table.Td ff="monospace">
                  {row.headSha ? row.headSha.slice(0, 7) : '-'}
                  {isMoved && (
                    <Badge size="xs" color="orange" ml={4} data-testid="deck-pr-moved">
                      moved
                    </Badge>
                  )}
                </Table.Td>
                <Table.Td>
                  <Badge size="xs" color={PR_RISK_COLOR[row.risk] ?? 'gray'} variant="filled">
                    {row.risk} risk
                  </Badge>
                </Table.Td>
                <Table.Td>
                  <Badge size="xs" variant="light" color={TONE_COLOR[row.testsTone] ?? 'gray'} tt="none">
                    {row.tests}
                  </Badge>
                </Table.Td>
              </Table.Tr>
            )
          })}
        </Table.Tbody>
      </Table>
    </Stack>
  )
}

export function BlockCard({ children, testId }: { children: ReactNode; testId?: string }) {
  return (
    <Paper withBorder radius="md" p="sm" mb="sm" data-testid={testId}>
      {children}
    </Paper>
  )
}
