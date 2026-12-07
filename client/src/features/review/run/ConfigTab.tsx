import { Accordion, Alert, Anchor, Badge, Box, Button, Code, Group, SegmentedControl, Stack, Table, Tabs, Text, TextInput, Tooltip } from '@mantine/core'
import { useMutation, useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import { getApiErrorMessage } from '../../../api/client'
import {
  LAYER_COLORS,
  layerKind,
  reviewConfigApi,
  type ConfigDiff,
  type ConfigDiffSide,
  type EffectiveConfig,
  type EffectiveLayer,
  type EffectivePrompt,
} from '../../../api/reviewConfig'
import type { ReviewRunDetailDto } from '../../../api/reviewEngine'
import { currentReviewApiMode } from '../reviewApi'
import { FinalPromptsPanel } from './FinalPrompts'
import { PolicyTab } from './PolicyTab'
import { RiskTierPanel } from './RiskTierPanel'

const SECTIONS = ['overview', 'checks', 'prompts', 'workflow', 'models', 'policy', 'guards', 'diff'] as const
export type ConfigSection = (typeof SECTIONS)[number]

const short = (hash: string | null | undefined) => (hash ? hash.slice(0, 12) : '')

function colorOf(label: string | null | undefined) {
  return LAYER_COLORS[layerKind(label)] ?? 'gray'
}

/** A layer label as a badge coloured by its kind, with where it lives and a link to its commit. */
export function SetBy({ label, layers }: { label: string | null | undefined; layers: EffectiveLayer[] }) {
  if (!label) return null
  const layer = layers.find((l) => l.label === label)
  const tip = layer ? [layer.repo && `${layer.repo}:${layer.path ?? ''}`, layer.sha && `@ ${layer.sha}`, layer.selected].filter(Boolean).join('\n') : label
  const badge = (
    <Badge size="xs" variant="light" color={colorOf(label)} style={{ textTransform: 'none' }} data-testid="set-by">
      {label}
    </Badge>
  )
  return (
    <Tooltip label={tip} multiline w={360} style={{ whiteSpace: 'pre-line' }} withArrow openDelay={200}>
      {layer?.link ? (
        <Anchor href={layer.link} target="_blank" rel="noreferrer">
          {badge}
        </Anchor>
      ) : (
        badge
      )}
    </Tooltip>
  )
}

function LockBadge({ state }: { state: string | null | undefined }) {
  if (!state) return null
  const color = state === 'conflict' ? 'red' : state === 'drifted-touched' ? 'orange' : state === 'drifted-clean' ? 'yellow' : state === 'unlocked' ? 'gray' : 'green'
  return (
    <Badge size="xs" variant="outline" color={color}>
      {state}
    </Badge>
  )
}

/** A prompt's text, each segment on the background of the layer kind that set it, with who wrote and who patched it. */
export function PromptText({ prompt, layers }: { prompt: EffectivePrompt; layers: EffectiveLayer[] }) {
  return (
    <Box
      component="pre"
      fz="xs"
      p="xs"
      style={{ whiteSpace: 'pre-wrap', wordBreak: 'break-word', border: '1px solid var(--mantine-color-default-border)', borderRadius: 4, margin: 0 }}
      data-testid={`prompt-text-${prompt.target}`}
    >
      {prompt.segments.map((s, i) => {
        const written = layers.find((l) => l.label === s.layer)
        const tip = [`set by ${s.setBy}`, s.anchor ? `section ${s.anchor}` : null, s.patchedBy.length ? s.patchedBy.join('; ') : null, written?.sha ? `written by ${s.layer} @ ${short(written.sha)}` : `written by ${s.layer}`]
          .filter(Boolean)
          .join('\n')
        return (
          <Tooltip key={i} label={tip} multiline w={360} style={{ whiteSpace: 'pre-line' }} openDelay={300}>
            <span data-set-by={s.setBy} data-layer-kind={layerKind(s.setBy)} style={{ background: `var(--mantine-color-${colorOf(s.setBy)}-light)` }}>
              {s.text}
            </span>
          </Tooltip>
        )
      })}
    </Box>
  )
}

function Overview({ view }: { view: EffectiveConfig }) {
  return (
    <Stack gap="sm">
      <Group gap="xs" wrap="wrap">
        <Text size="sm">
          <strong>Config</strong> {view.mode === 'run' ? 'the run used' : 'a run would get now'}
        </Text>
        <Tooltip label={view.hashes.configHash}>
          <Code data-testid="config-hash">{short(view.hashes.configHash)}</Code>
        </Tooltip>
        {view.team && (
          <Text size="xs" c="dimmed">
            team {view.team}
            {view.teamReason ? ` (${view.teamReason})` : ''}
          </Text>
        )}
        {view.facets.map((f) => (
          <Badge key={f.name} size="xs" color="cyan" variant="light" title={f.reason}>
            facet {f.name}
          </Badge>
        ))}
        {/* GitHub #196: the change's risk tier; the Policy section shows its files and reason in full */}
        <RiskTierPanel tier={view.policy?.riskTier} compact />
      </Group>
      {view.drift.map((d) => (
        <Alert key={d} color="orange" p="xs">
          {d}
        </Alert>
      ))}
      {view.problems.map((p) => (
        <Alert key={p} color="yellow" p="xs">
          {p}
        </Alert>
      ))}
      <Table withTableBorder fz="xs">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>Kind</Table.Th>
            <Table.Th>Effective hash</Table.Th>
            <Table.Th>Recorded (layer inputs)</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {Object.entries(view.hashes.kinds).map(([kind, hash]) => (
            <Table.Tr key={kind}>
              <Table.Td>{kind}</Table.Td>
              <Table.Td>
                <Code>{short(hash)}</Code>
              </Table.Td>
              <Table.Td>{view.recordedKinds?.[kind] ? <Code>{short(view.recordedKinds[kind])}</Code> : null}</Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      <Text size="sm" fw={600}>
        Layers
      </Text>
      <Table withTableBorder fz="xs" data-testid="config-layers">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>Layer</Table.Th>
            <Table.Th>Source</Table.Th>
            <Table.Th>Commit</Table.Th>
            <Table.Th>Why</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {view.layers.map((l) => (
            <Table.Tr key={l.label}>
              <Table.Td>
                <SetBy label={l.label} layers={view.layers} />
                {l.candidate && (
                  <Badge size="xs" ml={4} color="pink" variant="outline">
                    candidate
                  </Badge>
                )}
              </Table.Td>
              <Table.Td>{l.repo ? `${l.repo}:${l.path ?? ''}` : ''}</Table.Td>
              <Table.Td>
                {l.sha && (l.link ? <Anchor href={l.link} target="_blank" rel="noreferrer" size="xs">{short(l.sha)}</Anchor> : <Code>{short(l.sha)}</Code>)}
                {l.ref && !l.pinned ? ` (${l.ref})` : ''}
              </Table.Td>
              <Table.Td>{l.selected}</Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      {view.items.length > 0 && (
        <>
          <Text size="sm" fw={600}>
            Lock state of each override
          </Text>
          <Table withTableBorder fz="xs" data-testid="config-items">
            <Table.Thead>
              <Table.Tr>
                <Table.Th>Override</Table.Th>
                <Table.Th>State</Table.Th>
                <Table.Th>What the run did</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {view.items.map((i) => (
                <Table.Tr key={`${i.layer}|${i.file}|${i.target ?? ''}`}>
                  <Table.Td>
                    <SetBy label={i.layer} layers={view.layers} /> <Code>{i.file}</Code> {i.target}
                  </Table.Td>
                  <Table.Td>
                    <LockBadge state={i.state} />
                  </Table.Td>
                  <Table.Td>{i.action}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </>
      )}
    </Stack>
  )
}

function Checks({ view }: { view: EffectiveConfig }) {
  const [filter, setFilter] = useState('')
  const needle = filter.trim().toLowerCase()
  const rows = view.checks.filter((c) => !needle || `${c.id} ${c.title} ${c.layer} ${c.action}`.toLowerCase().includes(needle))
  return (
    <Stack gap="xs">
      <Text size="xs" c="dimmed">
        {view.checkSources}
      </Text>
      <TextInput size="xs" placeholder="Filter by check, layer or action" value={filter} onChange={(e) => setFilter(e.currentTarget.value)} />
      <Table striped withTableBorder fz="xs">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>Check</Table.Th>
            <Table.Th>What the layers did</Table.Th>
            <Table.Th>Set by</Table.Th>
            <Table.Th>Fields</Table.Th>
            <Table.Th>Lock</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {rows.map((c) => (
            <Table.Tr key={c.id} data-testid={`config-check-${c.id}`}>
              <Table.Td>
                <Code>{c.id}</Code> {c.title}
                {c.file && (
                  <Text size="xs" c="dimmed">
                    {c.link ? (
                      <Anchor href={c.link} target="_blank" rel="noreferrer" size="xs">
                        {c.file}
                      </Anchor>
                    ) : (
                      c.file
                    )}
                  </Text>
                )}
              </Table.Td>
              <Table.Td>
                <Badge size="xs" variant="light" color={c.action === 'disabled' ? 'red' : c.action === 'default' ? 'gray' : 'indigo'}>
                  {c.action}
                </Badge>
                {c.replaced && (
                  <Text size="xs" c="dimmed">
                    replaces {c.replaced}
                  </Text>
                )}
                {c.patchedBy.map((p) => (
                  <Text key={p} size="xs" c="dimmed">
                    {p}
                  </Text>
                ))}
              </Table.Td>
              <Table.Td>
                <SetBy label={c.layer} layers={view.layers} />
              </Table.Td>
              <Table.Td>
                <Stack gap={2}>
                  {c.fields.map((f) => (
                    <Group key={f.field} gap={4} wrap="nowrap">
                      <Text size="xs">
                        {f.field}: <strong>{f.value}</strong>
                      </Text>
                      {f.setBy !== c.layer && <SetBy label={f.setBy} layers={view.layers} />}
                    </Group>
                  ))}
                </Stack>
              </Table.Td>
              <Table.Td>
                <LockBadge state={c.lock} />
                <GuardBadge guard={c.guard} />
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Stack>
  )
}

/** GitHub #181: the Prompts section: each prompt by the layers that set it (#178), or the final prompt of every node as sent. */
function Prompts({ view, run }: { view: EffectiveConfig; run: ReviewRunDetailDto }) {
  const [mode, setMode] = useState<'sources' | 'final'>('sources')
  return (
    <Stack gap="xs">
      <SegmentedControl
        size="xs"
        value={mode}
        onChange={(v) => setMode(v as 'sources' | 'final')}
        data={[
          { value: 'sources', label: 'Prompt sources by layer' },
          { value: 'final', label: 'Final prompts as sent' },
        ]}
        w="fit-content"
      />
      {mode === 'final' ? <FinalPromptsPanel run={run} /> : <PromptSources view={view} />}
    </Stack>
  )
}

function PromptSources({ view }: { view: EffectiveConfig }) {
  const layered = view.prompts.filter((p) => !p.target.startsWith('check:') || p.layers.some((l) => layerKind(l) !== 'system'))
  const rest = view.prompts.filter((p) => !layered.includes(p))
  const kinds = Array.from(new Set(view.prompts.flatMap((p) => p.segments.map((s) => layerKind(s.setBy)))))
  return (
    <Stack gap="xs">
      <Group gap={4}>
        <Text size="xs" c="dimmed">
          Text coloured by the layer that set it:
        </Text>
        {kinds.map((k) => (
          <Badge key={k} size="xs" variant="light" color={LAYER_COLORS[k]}>
            {k}
          </Badge>
        ))}
      </Group>
      <Accordion multiple defaultValue={layered.filter((p) => !p.target.startsWith('check:')).map((p) => p.target)} variant="separated">
        {[...layered, ...rest].map((p) => (
          <Accordion.Item key={p.target} value={p.target} data-testid={`config-prompt-${p.target}`}>
            <Accordion.Control>
              <Group gap={6} wrap="wrap">
                <Text size="sm">{p.title}</Text>
                {p.layers.map((l) => (
                  <SetBy key={l} label={l} layers={view.layers} />
                ))}
                {p.conflict && (
                  <Badge size="xs" color="red">
                    patch conflict
                  </Badge>
                )}
                <LockBadge state={p.lock} />
              </Group>
            </Accordion.Control>
            <Accordion.Panel>
              <PromptText prompt={p} layers={view.layers} />
              {p.patches.length > 0 && (
                <Stack gap={2} mt={4}>
                  {p.patches.map((r, i) => (
                    <Text key={i} size="xs" c={r.outcome === 'applied' ? 'dimmed' : r.outcome === 'refused' ? 'orange' : 'red'}>
                      {r.layer}: {r.file}: @{r.op} {r.anchor} ({r.outcome}){r.problem ? `: ${r.problem}` : ''}
                    </Text>
                  ))}
                </Stack>
              )}
            </Accordion.Panel>
          </Accordion.Item>
        ))}
      </Accordion>
    </Stack>
  )
}

function Workflow({ view }: { view: EffectiveConfig }) {
  return (
    <Stack gap="xs">
      <Group gap="xs">
        <Text size="sm">
          <strong>{view.workflow.name}</strong>
        </Text>
        <Code>{short(view.workflow.hash)}</Code>
      </Group>
      {view.workflow.notes.map((n) => (
        <Text key={n} size="xs" c="dimmed">
          {n}
        </Text>
      ))}
      <Table striped withTableBorder fz="xs">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>Node</Table.Th>
            <Table.Th>Step</Table.Th>
            <Table.Th>Change</Table.Th>
            <Table.Th>Set by</Table.Th>
            <Table.Th>Lock</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {view.workflow.nodes.map((n) => (
            <Table.Tr key={n.id} data-testid={`config-node-${n.id}`} style={n.change === 'skipped' || n.change === 'removed' ? { opacity: 0.6 } : undefined}>
              <Table.Td>
                <Code>{n.id}</Code>
                {n.section ? ` (${n.section})` : ''}
              </Table.Td>
              <Table.Td>
                {n.kind} {n.run}
              </Table.Td>
              <Table.Td>
                <Badge size="xs" variant="light" color={n.change === 'default' ? 'gray' : n.change === 'skipped' || n.change === 'removed' ? 'red' : 'indigo'}>
                  {n.change}
                </Badge>
              </Table.Td>
              <Table.Td>
                <SetBy label={n.layer} layers={view.layers} />
              </Table.Td>
              <Table.Td>
                <LockBadge state={n.lock} />
                <GuardBadge guard={n.guard} />
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Stack>
  )
}

function Models({ view }: { view: EffectiveConfig }) {
  return (
    <Stack gap="xs">
      <Table striped withTableBorder fz="xs">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>Check</Table.Th>
            <Table.Th>Model</Table.Th>
            <Table.Th>Rule</Table.Th>
            <Table.Th>Set by</Table.Th>
            <Table.Th>Group</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {view.models.checks.map((r) => (
            <Table.Tr key={r.checkId} data-testid={`config-model-${r.checkId}`}>
              <Table.Td>
                <Code>{r.checkId}</Code> {r.category}
              </Table.Td>
              <Table.Td>
                {r.kind} <strong>{r.name}</strong>
                {r.fallback ? `, fallback ${r.fallback}` : ''}
              </Table.Td>
              <Table.Td>
                {r.rule}
                {r.ruleKey ? ` ${r.ruleKey}` : ''}
                {r.guard && (
                  <Text size="xs" c="orange" data-testid={`config-model-guard-${r.checkId}`}>
                    {r.guard}
                  </Text>
                )}
              </Table.Td>
              <Table.Td>
                <SetBy label={r.setBy} layers={view.layers} />
              </Table.Td>
              <Table.Td>{r.group}</Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      {view.models.rules.length > 0 && (
        <Table withTableBorder fz="xs">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>Routing rule</Table.Th>
              <Table.Th>Route</Table.Th>
              <Table.Th>Set by</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {view.models.rules.map((r) => (
              <Table.Tr key={`${r.section}:${r.key}`}>
                <Table.Td>
                  {r.section} {r.key}
                </Table.Td>
                <Table.Td>{r.route}</Table.Td>
                <Table.Td>
                  <SetBy label={r.setBy} layers={view.layers} />
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
      {view.models.groups.length > 0 && (
        <Table withTableBorder fz="xs">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>Reviewer group</Table.Th>
              <Table.Th>Tier</Table.Th>
              <Table.Th>Route</Table.Th>
              <Table.Th>Checks</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {view.models.groups.map((g) => (
              <Table.Tr key={g.key}>
                <Table.Td>
                  <Code>{g.key}</Code>
                </Table.Td>
                <Table.Td>{g.tier}</Table.Td>
                <Table.Td>{g.route}</Table.Td>
                <Table.Td>{g.checkIds.join(', ')}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
    </Stack>
  )
}

function GuardBadge({ guard }: { guard: string | null | undefined }) {
  if (!guard) return null
  return (
    <Tooltip label={guard} multiline w={360} withArrow openDelay={200}>
      <Badge size="xs" variant="outline" color="orange" data-testid="guard-badge">
        guarded
      </Badge>
    </Tooltip>
  )
}

/**
 * GitHub #179: the guards in force (each with the layer that set it; a guard binds every layer below it) and every change a guard
 * refused, every model route it raised and every change of this pull request it would refuse once merged, with the layer that tried.
 */
export function Guards({ view }: { view: EffectiveConfig }) {
  const rules = view.guards?.rules ?? []
  const decisions = view.guards?.decisions ?? []
  if (rules.length === 0 && decisions.length === 0)
    return (
      <Text size="sm" c="dimmed">
        No guard is configured: every layer may change every kind (the reviewer brief&apos;s task and answer format stay locked).
      </Text>
    )
  return (
    <Stack gap="xs" data-testid="config-guards">
      {decisions.length > 0 && (
        <Table striped withTableBorder fz="xs">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>Outcome</Table.Th>
              <Table.Th>Change</Table.Th>
              <Table.Th>Tried by</Table.Th>
              <Table.Th>Guard</Table.Th>
              <Table.Th>Set by</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {decisions.map((d, i) => (
              <Table.Tr key={i} data-testid={`config-guard-decision-${d.kind}-${d.target}`}>
                <Table.Td>
                  <Badge size="xs" variant="light" color={d.outcome === 'raised' ? 'yellow' : d.outcome === 'flagged' ? 'grape' : 'orange'}>
                    {d.outcome}
                  </Badge>
                </Table.Td>
                <Table.Td>
                  <Text size="xs">
                    {d.kind}: {d.change} <Code>{d.target}</Code>
                  </Text>
                  {d.message && (
                    <Text size="xs" c="dimmed">
                      {d.message}
                    </Text>
                  )}
                </Table.Td>
                <Table.Td>
                  <SetBy label={d.layer} layers={view.layers} />
                </Table.Td>
                <Table.Td>
                  <Code>{d.guard}</Code>
                </Table.Td>
                <Table.Td>
                  <SetBy label={d.guardLayer} layers={view.layers} />
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
      {rules.length > 0 && (
        <Table withTableBorder fz="xs">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>Kind</Table.Th>
              <Table.Th>Guard</Table.Th>
              <Table.Th>Set by (binds the layers below it)</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {rules.map((r, i) => (
              <Table.Tr key={i} data-testid={`config-guard-rule-${r.rule}-${r.target}`}>
                <Table.Td>{r.kind}</Table.Td>
                <Table.Td>
                  <Code>{r.description}</Code>
                </Table.Td>
                <Table.Td>
                  <SetBy label={r.layer} layers={view.layers} />
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
    </Stack>
  )
}

/** The diff of this run's configuration with another run, or with a preview of the same repo now (optionally a candidate team commit). */
export function ConfigDiffView({ run }: { run: ReviewRunDetailDto }) {
  const [mode, setMode] = useState<'preview' | 'run'>('preview')
  const [otherRun, setOtherRun] = useState('')
  const [team, setTeam] = useState('')
  const [teamSha, setTeamSha] = useState('')
  const baseSha = run.iterations[0]?.baseSha ?? undefined
  const diff = useMutation({
    mutationFn: () => {
      const right: ConfigDiffSide =
        mode === 'run'
          ? { runId: otherRun.trim() }
          : {
              preview: {
                repo: run.subject.repo,
                host: run.subject.host,
                baseSha,
                prNumber: run.subject.prNumber ?? undefined,
                team: team.trim() || undefined,
                bundles: teamSha.trim() ? [{ layer: 'team', sha: teamSha.trim() }] : undefined,
              },
            }
      return reviewConfigApi.diff({ runId: run.id }, right)
    },
  })
  return (
    <Stack gap="xs">
      <Group gap="xs" align="flex-end" wrap="wrap">
        <SegmentedControl
          size="xs"
          value={mode}
          onChange={(v) => setMode(v as 'preview' | 'run')}
          data={[
            { value: 'preview', label: 'This repo now' },
            { value: 'run', label: 'Another run' },
          ]}
        />
        {mode === 'run' ? (
          <TextInput size="xs" label="Run id" value={otherRun} onChange={(e) => setOtherRun(e.currentTarget.value)} w={320} />
        ) : (
          <>
            <TextInput size="xs" label="Team (optional)" placeholder="org/team" value={team} onChange={(e) => setTeam(e.currentTarget.value)} />
            <TextInput size="xs" label="Candidate team bundle commit (optional)" value={teamSha} onChange={(e) => setTeamSha(e.currentTarget.value)} w={300} />
          </>
        )}
        <Button size="xs" onClick={() => diff.mutate()} loading={diff.isPending} disabled={mode === 'run' && !otherRun.trim()}>
          Compare
        </Button>
      </Group>
      {diff.error && <Alert color="red">{getApiErrorMessage(diff.error, 'Could not compare the configurations.')}</Alert>}
      {diff.data && <DiffResult diff={diff.data} />}
    </Stack>
  )
}

export function DiffResult({ diff }: { diff: ConfigDiff }) {
  return (
    <Stack gap="xs" data-testid="config-diff">
      <Text size="sm">
        {diff.left} → {diff.right}: {diff.same ? 'the same configuration' : `${diff.changes.length} change${diff.changes.length === 1 ? '' : 's'}`}
      </Text>
      <Group gap={4}>
        {diff.kinds.map((k) => (
          <Badge key={k.kind} size="xs" variant={k.changed ? 'filled' : 'light'} color={k.changed ? 'orange' : 'gray'}>
            {k.kind}
            {k.changed ? ' changed' : ''}
          </Badge>
        ))}
      </Group>
      {diff.changes.length > 0 && (
        <Table striped withTableBorder fz="xs">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>Kind</Table.Th>
              <Table.Th>Key</Table.Th>
              <Table.Th>Before</Table.Th>
              <Table.Th>After</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {diff.changes.map((c) => (
              <Table.Tr key={`${c.kind}|${c.key}`} data-testid={`config-change-${c.key}`}>
                <Table.Td>{c.kind}</Table.Td>
                <Table.Td>
                  <Code>{c.key}</Code> <Text span size="xs" c="dimmed">{c.change}</Text>
                </Table.Td>
                <Table.Td>
                  {c.left}
                  {c.leftSetBy && (
                    <Badge size="xs" ml={4} variant="light" color={colorOf(c.leftSetBy)} style={{ textTransform: 'none' }}>
                      {c.leftSetBy}
                    </Badge>
                  )}
                </Table.Td>
                <Table.Td>
                  {c.right}
                  {c.rightSetBy && (
                    <Badge size="xs" ml={4} variant="light" color={colorOf(c.rightSetBy)} style={{ textTransform: 'none' }}>
                      {c.rightSetBy}
                    </Badge>
                  )}
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
    </Stack>
  )
}

/**
 * GitHub #178: the run's effective configuration (`GET /api/review-runs/{id}/config`), one section per kind: the layer stack and hashes,
 * checks, prompts (text coloured by the layer that set it), the workflow graph, model routing, the policy (GitHub #160's view) and a
 * diff with another run or a preview of the repo now. Every row says which layer set it, with its commit.
 */
export function ConfigTab({ run, initialSection }: { run: ReviewRunDetailDto; initialSection?: ConfigSection }) {
  const live = currentReviewApiMode() === 'http'
  const [section, setSection] = useState<ConfigSection>(initialSection ?? 'overview')
  const config = useQuery({
    queryKey: ['reviewRunConfig', run.id],
    queryFn: () => reviewConfigApi.runConfig(run.id),
    enabled: live && section !== 'policy',
    retry: false,
  })

  if (!live) return <Text size="sm" c="dimmed">The effective configuration is read from the live API.</Text>
  return (
    <Tabs value={section} onChange={(v) => setSection((SECTIONS.find((s) => s === v) ?? 'overview') as ConfigSection)} variant="pills" data-testid="run-config">
      <Tabs.List mb="xs">
        <Tabs.Tab value="overview">Layers</Tabs.Tab>
        <Tabs.Tab value="checks">Checks</Tabs.Tab>
        <Tabs.Tab value="prompts">Prompts</Tabs.Tab>
        <Tabs.Tab value="workflow">Workflow</Tabs.Tab>
        <Tabs.Tab value="models">Models</Tabs.Tab>
        <Tabs.Tab value="policy">Policy</Tabs.Tab>
        <Tabs.Tab value="guards">Guards</Tabs.Tab>
        <Tabs.Tab value="diff">Diff</Tabs.Tab>
      </Tabs.List>
      {section === 'policy' ? (
        <PolicyTab runId={run.id} />
      ) : section === 'diff' ? (
        <ConfigDiffView run={run} />
      ) : config.error ? (
        <Alert color="red" title="Could not load the run's configuration">
          {getApiErrorMessage(config.error, 'Could not load the configuration.')}
        </Alert>
      ) : !config.data ? (
        <Text size="sm" c="dimmed">
          Loading the configuration…
        </Text>
      ) : section === 'checks' ? (
        <Checks view={config.data} />
      ) : section === 'prompts' ? (
        <Prompts view={config.data} run={run} />
      ) : section === 'workflow' ? (
        <Workflow view={config.data} />
      ) : section === 'models' ? (
        <Models view={config.data} />
      ) : section === 'guards' ? (
        <Guards view={config.data} />
      ) : (
        <Overview view={config.data} />
      )}
    </Tabs>
  )
}
