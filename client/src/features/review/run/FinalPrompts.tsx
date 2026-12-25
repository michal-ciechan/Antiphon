import { UserAvatar } from '../../../shared/people/UserAvatar'
import { Accordion, Alert, Anchor, Badge, Box, Button, Code, Group, SegmentedControl, Select, Stack, Table, Text, TextInput, Textarea, Tooltip } from '@mantine/core'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useState } from 'react'
import { getApiErrorMessage } from '../../../api/client'
import {
  LAYER_COLORS,
  layerKind,
  reviewConfigApi,
  type FinalPrompt,
  type FinalPromptDiff,
  type FinalPromptSection,
  type FinalPrompts,
  type PromptChange,
} from '../../../api/reviewConfig'
import type { ReviewRunDetailDto } from '../../../api/reviewEngine'
import { checkedPrUrl } from '../../../shared/prLinks'

/** GitHub #181: one colour per source kind: the layer kinds' colours, and three more for patches, run values and generated text. */
function sectionColor(kind: string): string {
  if (kind === 'patch') return 'yellow'
  if (kind === 'template-variable') return 'lime'
  if (kind === 'generated') return 'pink'
  return LAYER_COLORS[layerKind(kind === 'built-in' ? 'system' : kind)] ?? 'gray'
}

const KINDS = ['built-in', 'instance', 'org', 'team', 'facet', 'repo', 'run', 'patch', 'template-variable', 'generated']

/** Where a change request on a section applies: its prompt, section and the final prompt it was picked in. */
interface ChangeTarget {
  target: string
  anchor?: string | null
  promptKey: string
  source: string
}

function SectionText({ section, onPick }: { section: FinalPromptSection; onPick: (s: FinalPromptSection) => void }) {
  const tip = [
    `${section.kind}: ${section.source}`,
    section.setBy ? `set by ${section.setBy}` : null,
    section.layer && section.layer !== section.setBy ? `written by ${section.layer}` : null,
    section.patchedBy.length ? section.patchedBy.join('; ') : null,
    section.file ? `file ${section.file}` : null,
    section.commit ? `commit ${section.commit.slice(0, 12)}` : null,
    section.guard ? `locked: ${section.guard}` : null,
    `${section.tokens} tokens`,
    section.target ? 'click to request a change here' : null,
  ]
    .filter(Boolean)
    .join('\n')
  return (
    <Tooltip label={tip} multiline w={380} style={{ whiteSpace: 'pre-line' }} openDelay={300}>
      <span
        data-kind={section.kind}
        data-target={section.target ?? undefined}
        data-anchor={section.anchor ?? undefined}
        onClick={section.target ? () => onPick(section) : undefined}
        style={{ background: `var(--mantine-color-${sectionColor(section.kind)}-light)`, cursor: section.target ? 'pointer' : undefined }}
      >
        {section.text}
      </span>
    </Tooltip>
  )
}

function PromptView({ prompt, onPick }: { prompt: FinalPrompt; onPick: (t: ChangeTarget) => void }) {
  const pick = (s: FinalPromptSection) => s.target && onPick({ target: s.target, anchor: s.anchor, promptKey: prompt.key, source: s.source })
  const linked = Array.from(new Map(prompt.parts.flatMap((p) => p.sections).filter((s) => s.link || s.commitLink).map((s) => [s.source, s])).values())
  return (
    <Stack gap={6}>
      {prompt.cacheOrigin && (
        <Group gap={6} data-testid="cache-origin">
          <Badge size="xs" color="teal" variant="light">
            cache hit
          </Badge>
          <Text size="xs">
            {prompt.cacheOrigin.runId ? (
              <>
                prompt from run{' '}
                <Anchor size="xs" href={`/reviews/${encodeURIComponent(prompt.cacheOrigin.runId)}`}>
                  {prompt.cacheOrigin.runId.slice(0, 8)}
                </Anchor>
                {prompt.cacheOrigin.nodeId ? ` (${prompt.cacheOrigin.nodeId}${prompt.cacheOrigin.itemKey ? `/${prompt.cacheOrigin.itemKey}` : ''})` : ''}
                {prompt.cacheOrigin.callId ? `, call ${prompt.cacheOrigin.callId.slice(0, 8)}` : ''}
              </>
            ) : (
              'prompt from an unknown or unreadable run'
            )}
            {prompt.cacheOrigin.promptFrom === 'reconstructed' ? "; shown rebuilt from this execution's pack" : ''}
          </Text>
        </Group>
      )}
      <Group gap={6} wrap="wrap">
        <Badge size="xs" variant="outline">
          {prompt.source}
        </Badge>
        {prompt.transport && <Badge size="xs" variant="light">{prompt.transport}</Badge>}
        {prompt.dialect && <Badge size="xs" variant="light">{prompt.dialect}</Badge>}
        {prompt.model && <Text size="xs">{prompt.model}</Text>}
        <Text size="xs" c="dimmed">
          {prompt.tokens.toLocaleString()} tokens (estimate)
          {prompt.usage ? `; the call used ${prompt.usage.inputTokens.toLocaleString()} input (${prompt.usage.cacheReadTokens.toLocaleString()} cache read, ${prompt.usage.cacheWriteTokens.toLocaleString()} written)` : ''}
        </Text>
        {prompt.matchesRequest != null && (
          <Badge size="xs" color={prompt.matchesRequest ? 'green' : 'red'} data-testid="matches-request">
            {prompt.matchesRequest ? 'matches the stored request byte for byte' : 'differs from the stored request'}
          </Badge>
        )}
        {prompt.requestUrl && (
          <Anchor size="xs" href={prompt.requestUrl} target="_blank" rel="noreferrer">
            stored request
          </Anchor>
        )}
      </Group>
      {prompt.problems.map((p) => (
        <Text key={p} size="xs" c="dimmed">
          {p}
        </Text>
      ))}
      {prompt.parts.length === 0 && (
        <Text size="xs" c="dimmed">
          No prompt text could be read for this execution.
        </Text>
      )}
      {prompt.parts.map((part, index) => (
        <Box key={`${index}-${part.part}`} data-testid={`final-part-${part.part}${part.name ? `-${part.name}` : ''}`}>
          <Group gap={6}>
            <Text size="xs" fw={600}>
              {part.part}
              {part.name ? `: ${part.name}` : ''}
            </Text>
            <Text size="xs" c="dimmed">
              {part.tokens.toLocaleString()} tokens
            </Text>
            {part.requestPath && part.requestPath.startsWith('/') && (
              <Code fz="xs" c="dimmed">
                {part.requestPath}
              </Code>
            )}
            {part.cacheBreakpoint && (
              <Badge size="xs" color="green" variant="light">
                cache breakpoint
              </Badge>
            )}
          </Group>
          <Box
            component="pre"
            fz="xs"
            p="xs"
            style={{ whiteSpace: 'pre-wrap', wordBreak: 'break-word', border: '1px solid var(--mantine-color-default-border)', borderRadius: 4, margin: 0, maxHeight: 480, overflow: 'auto' }}
          >
            {part.sections.map((s, i) => (
              <SectionText key={i} section={s} onPick={pick} />
            ))}
          </Box>
        </Box>
      ))}
      {linked.length > 0 && (
        <Stack gap={2}>
          {linked.map((s) => (
            <Text key={s.source} size="xs">
              {s.source}:{' '}
              {s.link ? (
                <Anchor size="xs" href={s.link} target="_blank" rel="noreferrer">
                  {s.file ?? 'file'}
                </Anchor>
              ) : null}{' '}
              {s.commitLink && (
                <Anchor size="xs" href={s.commitLink} target="_blank" rel="noreferrer">
                  {s.setBy ?? s.layer}
                </Anchor>
              )}
            </Text>
          ))}
        </Stack>
      )}
    </Stack>
  )
}

/** CARD-2537: a change's pull request link only through a checked URL of its layer repo. */
function changePrUrl(change: PromptChange): string | null {
  return checkedPrUrl(change.layerRepo ?? '', change.pullRequestNumber, change.pullRequestUrl)
}

/** The change table's `#n`: a link only through a checked URL, else text. */
function ChangePrLink({ change }: { change: PromptChange }) {
  if (!change.pullRequestUrl) return null
  const href = changePrUrl(change)
  return href ? (
    <Anchor size="xs" href={href} target="_blank" rel="noreferrer">
      #{change.pullRequestNumber}
    </Anchor>
  ) : (
    <Text span size="xs">
      #{change.pullRequestNumber}
    </Text>
  )
}

function ChangeResult({ change, onConfirmed }: { change: PromptChange; onConfirmed: (c: PromptChange) => void }) {
  const [suite, setSuite] = useState('')
  const confirm = useMutation({ mutationFn: () => reviewConfigApi.confirmChange(change.id, suite.trim() || undefined), onSuccess: onConfirmed })
  const prHref = changePrUrl(change)
  const color = change.status === 'opened' ? 'green' : change.status === 'proposed' ? 'blue' : change.status === 'refused' ? 'orange' : 'red'
  return (
    <Stack gap={4} data-testid="prompt-change-result">
      <Group gap={6}>
        <Badge color={color}>{change.status}</Badge>
        {change.layer && (
          <Text size="xs">
            {change.layerKind} layer <Code>{change.layer}</Code> in {change.layerRepo}: {change.filePath}
          </Text>
        )}
      </Group>
      {change.why && <Text size="xs">Why: {change.why}</Text>}
      {change.guard && (
        <Alert color="orange" p="xs" data-testid="prompt-change-guard">
          Refused by the guard {change.guard}
        </Alert>
      )}
      {change.problem && <Text size="xs" c={change.status === 'opened' ? 'dimmed' : 'red'}>{change.problem}</Text>}
      {change.patchText && <Code block>{change.patchText}</Code>}
      {change.promptDiff && (
        <Code block data-testid="prompt-change-diff">
          {change.promptDiff}
        </Code>
      )}
      {change.status === 'proposed' && (
        <Group gap="xs" align="flex-end">
          <TextInput size="xs" label="Eval suite (optional, team or org layer)" value={suite} onChange={(e) => setSuite(e.currentTarget.value)} />
          <Button size="xs" onClick={() => confirm.mutate()} loading={confirm.isPending}>
            Open the pull request
          </Button>
        </Group>
      )}
      {confirm.error && <Alert color="red">{getApiErrorMessage(confirm.error, 'Could not open the pull request.')}</Alert>}
      {prHref ? (
        <Anchor size="sm" href={prHref} target="_blank" rel="noreferrer" data-testid="prompt-change-pr">
          Pull request #{change.pullRequestNumber}
        </Anchor>
      ) : (
        change.pullRequestUrl && <Text size="sm" data-testid="prompt-change-pr">Pull request #{change.pullRequestNumber}</Text>
      )}
    </Stack>
  )
}

/** GitHub #181: "Request a change": the change in words on the picked prompt section; the agent's proposal and its diff; confirm opens the PR. */
export function RequestChangeBox({ run, target, onDone }: { run: ReviewRunDetailDto; target: ChangeTarget; onDone: () => void }) {
  const [words, setWords] = useState('')
  const [layer, setLayer] = useState<string | null>(null)
  const [result, setResult] = useState<PromptChange | null>(null)
  const ask = useMutation({
    mutationFn: () =>
      reviewConfigApi.requestChange({
        request: words.trim(),
        target: target.target,
        anchor: target.anchor ?? undefined,
        runId: run.id,
        promptKey: target.promptKey,
        layer: layer ?? undefined,
      }),
    onSuccess: (c) => {
      setResult(c)
      onDone()
    },
  })
  return (
    <Stack gap={6} p="xs" style={{ border: '1px solid var(--mantine-color-default-border)', borderRadius: 4 }} data-testid="request-change">
      <Text size="sm" fw={600}>
        Request a change to <Code>{target.target}</Code>
        {target.anchor ? (
          <>
            {' '}
            section <Code>{target.anchor}</Code>
          </>
        ) : null}
      </Text>
      <Textarea
        label="The change, in words"
        placeholder="For example: tell the security reviewer to ignore test-only secrets in fixtures"
        autosize
        minRows={2}
        value={words}
        onChange={(e) => setWords(e.currentTarget.value)}
      />
      <Group gap="xs" align="flex-end">
        <Select
          size="xs"
          label="Layer"
          placeholder="The agent picks"
          clearable
          data={[
            { value: 'repo', label: 'repo (.antiphon/review)' },
            { value: 'team', label: 'team bundle' },
            { value: 'org', label: 'org bundle' },
          ]}
          value={layer}
          onChange={setLayer}
        />
        <Button size="xs" onClick={() => ask.mutate()} loading={ask.isPending} disabled={!words.trim()}>
          Propose the change
        </Button>
      </Group>
      {ask.error && <Alert color="red">{getApiErrorMessage(ask.error, 'Could not propose the change.')}</Alert>}
      {result && <ChangeResult change={result} onConfirmed={setResult} />}
    </Stack>
  )
}

function PromptDiffResult({ diff }: { diff: FinalPromptDiff }) {
  return (
    <Stack gap="xs" data-testid="final-prompt-diff">
      <Text size="sm">
        {diff.left} → {diff.right}: {diff.same ? 'the same final prompts' : `${diff.changes.length} section change${diff.changes.length === 1 ? '' : 's'}`}
      </Text>
      {diff.changes.length > 0 && (
        <Table striped withTableBorder fz="xs">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>Prompt</Table.Th>
              <Table.Th>Section</Table.Th>
              <Table.Th>Before</Table.Th>
              <Table.Th>After</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {diff.changes.map((c) => (
              <Table.Tr key={`${c.prompt}|${c.key}`} data-testid={`final-change-${c.key}`}>
                <Table.Td>{c.prompt}</Table.Td>
                <Table.Td>
                  <Code>{c.key}</Code> <Text span size="xs" c="dimmed">{c.change}</Text>
                </Table.Td>
                <Table.Td>
                  {c.left} {c.leftSetBy && <Badge size="xs" variant="light" style={{ textTransform: 'none' }}>{c.leftSetBy}</Badge>}
                </Table.Td>
                <Table.Td>
                  {c.right} {c.rightSetBy && <Badge size="xs" variant="light" style={{ textTransform: 'none' }}>{c.rightSetBy}</Badge>}
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
      {diff.texts.map((t) => (
        <Box key={t.prompt}>
          <Text size="xs" fw={600}>
            {t.prompt}: +{t.added} −{t.removed}
          </Text>
          <Code block>{t.diff}</Code>
        </Box>
      ))}
    </Stack>
  )
}

/**
 * GitHub #181: the final prompts of the run (each node's prompt down to the text sent, every section coloured by its source with its layer,
 * file and commit, token counts and cache breakpoints), a preview of what a run would send now, a diff of the two, the "Request a change"
 * box on any section, and the change requests recorded for the run.
 */
export function FinalPromptsPanel({ run }: { run: ReviewRunDetailDto }) {
  const [mode, setMode] = useState<'run' | 'preview'>('run')
  const [target, setTarget] = useState<ChangeTarget | null>(null)
  const [team, setTeam] = useState('')
  const [candidate, setCandidate] = useState('')
  const queryClient = useQueryClient()
  // The repo now (the run's PR at its base), optionally for another team or with a candidate team bundle commit.
  const preview = {
    repo: run.subject.repo,
    host: run.subject.host,
    prNumber: run.subject.prNumber ?? undefined,
    baseSha: run.iterations[0]?.baseSha ?? undefined,
    team: team.trim() || undefined,
    bundles: candidate.trim() ? [{ layer: 'team', sha: candidate.trim() }] : undefined,
  }
  const runPrompts = useQuery({ queryKey: ['reviewRunPrompts', run.id], queryFn: () => reviewConfigApi.runPrompts(run.id), retry: false })
  const previewPrompts = useQuery({
    queryKey: ['reviewPreviewPrompts', run.id, preview.team, candidate.trim()],
    queryFn: () => reviewConfigApi.previewPrompts(preview, run.id),
    enabled: mode === 'preview',
    retry: false,
  })
  const diff = useMutation({ mutationFn: () => reviewConfigApi.diffPrompts({ runId: run.id }, { preview, groupsFromRun: run.id }) })
  const shown: FinalPrompts | undefined = mode === 'run' ? runPrompts.data : previewPrompts.data
  const error = mode === 'run' ? runPrompts.error : previewPrompts.error
  return (
    <Stack gap="xs" data-testid="final-prompts">
      <Group gap="xs" wrap="wrap">
        <SegmentedControl
          size="xs"
          value={mode}
          onChange={(v) => setMode(v as 'run' | 'preview')}
          data={[
            { value: 'run', label: 'As sent in this run' },
            { value: 'preview', label: 'Preview: what a run would send now' },
          ]}
        />
        <TextInput size="xs" placeholder="Team (optional, org/team)" value={team} onChange={(e) => setTeam(e.currentTarget.value)} aria-label="Preview team" />
        <TextInput
          size="xs"
          placeholder="Candidate team bundle commit (optional)"
          value={candidate}
          onChange={(e) => setCandidate(e.currentTarget.value)}
          aria-label="Candidate team bundle commit"
          w={280}
        />
        <Button size="xs" variant="light" onClick={() => diff.mutate()} loading={diff.isPending}>
          Diff with the repo now
        </Button>
      </Group>
      <Group gap={4}>
        <Text size="xs" c="dimmed">
          Text coloured by its source (click a section to request a change):
        </Text>
        {KINDS.map((k) => (
          <Badge key={k} size="xs" variant="light" color={sectionColor(k)}>
            {k}
          </Badge>
        ))}
      </Group>
      {diff.error && <Alert color="red">{getApiErrorMessage(diff.error, 'Could not compare the final prompts.')}</Alert>}
      {diff.data && <PromptDiffResult diff={diff.data} />}
      {target && (
        <RequestChangeBox run={run} target={target} onDone={() => queryClient.invalidateQueries({ queryKey: ['reviewRunPrompts', run.id] })} />
      )}
      {error ? (
        <Alert color="red">{getApiErrorMessage(error, 'Could not load the final prompts.')}</Alert>
      ) : !shown ? (
        <Text size="sm" c="dimmed">
          Loading the final prompts…
        </Text>
      ) : (
        <>
          {shown.problems.map((p) => (
            <Text key={p} size="xs" c="dimmed">
              {p}
            </Text>
          ))}
          {shown.prompts.length === 0 && <Text size="sm">No node of this run called a model.</Text>}
          <Accordion multiple variant="separated" defaultValue={shown.prompts.slice(0, 1).map((p) => p.key)}>
            {shown.prompts.map((p) => (
              <Accordion.Item key={p.key} value={p.key} data-testid={`final-prompt-${p.key}`}>
                <Accordion.Control>
                  <Group gap={6}>
                    <Text size="sm">{p.key}</Text>
                    <Text size="xs" c="dimmed">
                      {p.tokens.toLocaleString()} tokens
                    </Text>
                    {p.cacheOrigin && (
                      <Badge size="xs" color="teal" variant="light">
                        cache hit
                      </Badge>
                    )}
                  </Group>
                </Accordion.Control>
                <Accordion.Panel>
                  <PromptView prompt={p} onPick={setTarget} />
                </Accordion.Panel>
              </Accordion.Item>
            ))}
          </Accordion>
          {shown.changeRequests.length > 0 && (
            <Table striped withTableBorder fz="xs" data-testid="prompt-changes">
              <Table.Thead>
                <Table.Tr>
                  <Table.Th>Change request</Table.Th>
                  <Table.Th>Prompt</Table.Th>
                  <Table.Th>Layer</Table.Th>
                  <Table.Th>Status</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {shown.changeRequests.map((c) => (
                  <Table.Tr key={c.id}>
                    <Table.Td>
                      {c.request} {c.requestedBy && <UserAvatar login={c.requestedBy} size="xs" />}
                    </Table.Td>
                    <Table.Td>
                      <Code>{c.target}{c.anchor ? `#${c.anchor}` : ''}</Code>
                    </Table.Td>
                    <Table.Td>{c.layer ?? ''}</Table.Td>
                    <Table.Td>
                      {c.status}
                      {c.guard ? `: ${c.guard}` : ''}{' '}
                      <ChangePrLink change={c} />
                    </Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
          )}
        </>
      )}
    </Stack>
  )
}
