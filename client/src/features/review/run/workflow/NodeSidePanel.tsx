import { Anchor, Badge, Box, Button, Code, Group, Paper, Stack, Table, Text } from '@mantine/core'
import { useState, type ReactNode, type Ref } from 'react'
import { Link } from 'react-router'
import { TbAlertTriangle } from 'react-icons/tb'
import { reviewEngineKeys } from '../../../../api/reviewEngine'
import type { ContextPlanDto, DecisionCandidateDto, DecisionScoresDto, DiagnosticSeverity, NodeApprovalDto, NodeDecisionDto, NodeExecutionDto, NodePromptDto, WorkflowDiagnosticDto, WorkflowNodeDto, WorkflowNodePolicyDto, WorkflowPolicySource, WorkflowValidationDto } from '../../../../api/reviewEngine'
import { CheckLink } from '../../checks/CheckLink'
import { GateReasonList } from '../../checks/GateReasons'
import { CostText } from '../../components/CostText'
import { SectionLabel } from '../../components/SectionLabel'
import { ModelBadge } from '../../components/ReviewBadges'
import { NODE_KIND_META, tolerant } from '../../reviewMeta'
import { fmtCostExact, fmtDuration, fmtTokens } from '../../reviewFormat'
import { reviewApi } from '../../reviewApi'
import { CopyOutputButton } from './CopyOutputButton'
import { ExecutionRawArtifacts } from './ExecutionRawArtifacts'
import { ReviewDownloadMenu } from '../download/ReviewDownloadMenu'
import { outputPage, OUTPUT_PAGE_SIZE, summaryPreview, summaryWithoutLegacyWarnings } from './executionOutput'
import { ServerPagedText } from './ServerPagedText'
import classes from './NodeSidePanel.module.css'
import { workflowStatusMeta } from './overlay'

const WRAP_OUTPUT = { whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' } as const

function paramText(v: unknown): string {
  if (typeof v === 'string') return v
  return JSON.stringify(v)
}

/** GitHub #118: 'cache hit 1a2b3c4d5e6f saved $0.0007', 'cache miss 1a2b…', 'cache bypassed'. */
function cacheText(e: Pick<NodeExecutionDto, 'cacheStatus' | 'cacheKey' | 'cacheSavedUsd'>): string {
  const key = e.cacheKey ? ` ${e.cacheKey.slice(0, 12)}` : ''
  const saved = e.cacheSavedUsd ? ` saved ${fmtCostExact(e.cacheSavedUsd)}` : ''
  return `cache ${e.cacheStatus}${key}${saved}`
}

/** GitHub #152: where an execution's cost came from, as shown under its cost. */
const COST_SOURCE_TEXT: Record<string, { label: string; title: string }> = {
  cli: { label: 'CLI figure', title: "The CLI's own cost figure, from its built-in price table (no Review:Providers price row matched the model, or TrustCliCost is on)" },
  'price-table': { label: 'price table', title: 'Priced from the Review:Providers price table over the recorded tokens' },
  mixed: { label: 'price table + CLI', title: "Some models priced from the Review:Providers price table, the rest by the CLI's own figure" },
  unpriced: { label: 'unpriced', title: 'The CLI reports no cost and no Review:Providers price row matched: the cost is not known' },
}

/** GitHub #152 follow-up: the source label with the table that priced the call ('price table · gateway 2026-12'). */
function costSourceText(source: string | null | undefined, table?: string | null): { label: string; title: string } | null {
  if (!source) return null
  const text = COST_SOURCE_TEXT[source] ?? { label: source, title: `Cost source: ${source}` }
  return table ? { label: `${text.label} · ${table}`, title: `${text.title}. Priced by: ${table}` } : text
}

/** GitHub #162: 'cache 84k read · 5k write · 1k uncached', or null when the execution recorded no prompt cache use. */
function promptCacheText(e: Pick<NodeExecutionDto, 'promptCacheReadTokens' | 'promptCacheWriteTokens' | 'uncachedInputTokens'>): string | null {
  if (e.promptCacheReadTokens == null && e.promptCacheWriteTokens == null && e.uncachedInputTokens == null) return null
  return `cache ${fmtTokens(e.promptCacheReadTokens ?? 0)} read · ${fmtTokens(e.promptCacheWriteTokens ?? 0)} write · ${fmtTokens(e.uncachedInputTokens ?? 0)} uncached`
}

/** GitHub #164: a capped call's totals at the stop: '101 turns · 2.10M in · $1.20 · 8.8 min'. */
function capTotalsText(cap: NonNullable<NodeExecutionDto['cap']>): string {
  const turns = cap.turns != null ? `${cap.turns} turns · ` : ''
  return `${turns}${fmtTokens(cap.inputTokens)} in · ${fmtCostExact(cap.costUsd)} · ${cap.minutes.toFixed(1)} min`
}

/** GitHub #201: a reviewer call's '27 turns · 38 tool calls (Read 22, Grep 14, Glob 2)', or null when it counted none. */
function activityText(activity: NodeExecutionDto['activity']): string | null {
  if (!activity) return null
  const tools = Object.entries(activity.tools ?? {}).sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]))
  const byTool = tools.length > 0 ? ` (${tools.map(([name, count]) => `${name} ${count}`).join(', ')})` : ''
  return `${activity.turns} turns · ${activity.toolCalls} tool calls${byTool}`
}

/** GitHub #136: where an execution's cache details (key manifest, nearest entries, a hit's origin) are read. */
function cacheDetailsPath(runId: string, executionId: string): string {
  return `/api/review-runs/${encodeURIComponent(runId)}/nodes/${encodeURIComponent(executionId)}/cache`
}

/** GitHub #136: the one-line reason for the cache status, with a link to the details when the run is known. */
function CacheReason({ e, runId }: { e: NodeExecutionDto; runId?: string }) {
  if (!e.cacheStatus || !e.cacheReason) return null
  return (
    <Group gap={4} wrap="nowrap" maw={360}>
      <Text size="xs" c="dimmed" truncate="end" title={e.cacheReason} data-testid={`cache-reason-${e.id}`}>
        {e.cacheReason}
      </Text>
      {runId && (
        <Anchor size="xs" href={cacheDetailsPath(runId, e.id)} target="_blank" rel="noreferrer"
          aria-label={`Model-call cache details for ${e.nodeId}${e.itemKey ? ` ${e.itemKey}` : ''} iteration ${e.iteration}`}>
          details
        </Anchor>
      )}
    </Group>
  )
}

function ExecRow({ e, runId, current, now, showItem, showOutcome }: { e: NodeExecutionDto; runId?: string; current: boolean; now: number; showItem: boolean; showOutcome: boolean }) {
  const meta = workflowStatusMeta(e.status, e.kind)
  const costSource = costSourceText(e.costSource, e.costTable)
  const promptCache = promptCacheText(e)
  const activity = activityText(e.activity)
  return (
    <Table.Tr bg={current ? 'var(--mantine-color-default-hover)' : undefined}>
      <Table.Td>
        <Text size="xs" ff="monospace">
          it{e.iteration}
        </Text>
      </Table.Td>
      {showItem && (
        <Table.Td>
          <Text size="xs" fw={600}>
            {e.reviewerTaskId ? (
              <Anchor component={Link} size="xs" to={`/orchestrator?tab=delegations&task=${e.reviewerTaskId}`}
                aria-label={`Open reviewer task for ${e.itemKey}`}>
                {e.itemKey}
              </Anchor>
            ) : e.itemKey ?? '—'}
          </Text>
        </Table.Td>
      )}
      <Table.Td>
        <Text size="xs" fw={600} style={{ color: meta.hex }}>
          {meta.label}
        </Text>
        {e.cap && (
          <Stack gap={0} data-testid={`cap-${e.id}`}>
            <Text size="xs" c="orange" title="Stopped at a per-call cap (Review:Reviewers:Limits); the findings of its partial output were kept">
              {`capped: ${e.cap.reason}`}
            </Text>
            <Text size="xs" ff="monospace" c="dimmed">
              {capTotalsText(e.cap)}
            </Text>
          </Stack>
        )}
      </Table.Td>
      {showOutcome && (
        <Table.Td>
          <Text size="xs" ff="monospace" c={e.outcome ? 'blue.3' : 'dimmed'}>
            {e.outcome ? `→ ${e.outcome}` : '—'}
          </Text>
        </Table.Td>
      )}
      <Table.Td>
        {e.model ? <ModelBadge model={e.model} /> : <Text size="xs" c="dimmed">—</Text>}
        {e.cliName && (
          <Text size="xs" ff="monospace" c="dimmed" title="The one-shot CLI that ran this execution (GitHub #120)">
            {`cli ${e.cliName}${e.cliVersion ? ` ${e.cliVersion}` : ''}`}
          </Text>
        )}
        {e.cacheStatus && (
          <Text size="xs" ff="monospace" c="dimmed" title={e.cacheKey ? `Model-call cache key ${e.cacheKey} (GitHub #118)` : 'Model-call cache (GitHub #118)'}>
            {cacheText(e)}
          </Text>
        )}
        <CacheReason e={e} runId={runId} />
      </Table.Td>
      <Table.Td ta="right">
        <Text size="xs" ff="monospace" c="dimmed">
          {e.inputTokens || e.outputTokens ? `${fmtTokens(e.inputTokens)}/${fmtTokens(e.outputTokens)}` : '—'}
        </Text>
        {promptCache && (
          <Text
            size="xs"
            ff="monospace"
            c="dimmed"
            title="Provider prompt cache: input tokens read from the cache, written to it, and sent uncached"
            data-testid={`prompt-cache-${e.id}`}
          >
            {promptCache}
          </Text>
        )}
        {activity && (
          <Text size="xs" ff="monospace" c="dimmed" title="The reviewer call's agent turns and tool calls (GitHub #201)" data-testid={`activity-${e.id}`}>
            {activity}
          </Text>
        )}
      </Table.Td>
      <Table.Td ta="right">
        <CostText usd={e.costUsd} split={e.transport === 'Http' ? { actual: e.costUsd, estimate: 0 } : { actual: 0, estimate: e.costUsd }} />
        {costSource && (
          <Text size="xs" ff="monospace" c="dimmed" title={costSource.title} data-testid={`cost-source-${e.id}`}>
            {costSource.label}
          </Text>
        )}
        {e.credentialProfile && (
          <Text size="xs" ff="monospace" c="dimmed" title="The credential profile whose key paid for these calls (GitHub #157)"
            data-testid={`credential-profile-${e.id}`}>
            {`key ${e.credentialProfile}`}
          </Text>
        )}
        {e.credentialFingerprint && (
          <Text size="xs" ff="monospace" c="dimmed" title="Fingerprints of the keys these calls used, never the key (GitHub #158)"
            data-testid={`credential-fingerprint-${e.id}`}>
            {e.credentialFingerprint}
          </Text>
        )}
      </Table.Td>
      <Table.Td ta="right">
        <Text size="xs" c="dimmed">
          {fmtDuration(e.startedAt, e.completedAt, now)}
        </Text>
      </Table.Td>
    </Table.Tr>
  )
}

/** A summary the run detail carries only a preview of: the rest is read from the server (GH-61). */
function ServerSummaryOutput({ runId, execution, preview }: { runId: string; execution: NodeExecutionDto; preview: string }) {
  const [full, setFull] = useState(false)
  return (
    <>
      {full ? (
        <ServerPagedText
          queryKey={reviewEngineKeys.executionText(runId, execution.id, 'summary', null)}
          load={(offset) => reviewApi().getExecutionSummaryPage(runId, execution.id, offset)}
          stopAt={execution.summaryLength}
        />
      ) : (
        <Text component="pre" m={0} size="xs" ff="monospace" style={WRAP_OUTPUT}>{preview}</Text>
      )}
      <Group gap={4}>
        <Button variant="subtle" size="compact-xs" mt={4} onClick={() => setFull(!full)}>
          {full ? 'Show preview' : 'Show full output'}
        </Button>
        {!full && <CopyOutputButton value={preview} label="Copy preview" />}
      </Group>
    </>
  )
}

function SummaryOutput({ text, preview, readPage }: { text: string; preview: string; readPage: (page: number) => string }) {
  const length = text.length
  const [page, setPage] = useState<number | null>(null)
  const pages = Math.ceil(length / OUTPUT_PAGE_SIZE)
  const shownPage = Math.min(page ?? 0, pages - 1)
  return (
    <>
      <Text component="pre" m={0} size="xs" ff="monospace" style={WRAP_OUTPUT}>
        {page === null ? preview : readPage(shownPage)}
      </Text>
      {preview.length < length && (
        <Stack gap={4} mt={4} align="start">
          <Button variant="subtle" size="compact-xs" onClick={() => setPage(page === null ? 0 : null)}>
            {page === null ? 'Show full output' : 'Show preview'}
          </Button>
          {page !== null && pages > 1 && (
            <Group gap={4}>
              <Button variant="default" size="compact-xs" disabled={shownPage === 0} onClick={() => setPage(0)}>First page</Button>
              <Button variant="default" size="compact-xs" disabled={shownPage === 0} onClick={() => setPage(shownPage - 1)}>Previous page</Button>
              <Text size="xs" aria-live="polite">Page {shownPage + 1} of {pages}</Text>
              <Button variant="default" size="compact-xs" disabled={shownPage === pages - 1} onClick={() => setPage(shownPage + 1)}>Next page</Button>
              <Button variant="default" size="compact-xs" disabled={shownPage === pages - 1} onClick={() => setPage(pages - 1)}>Last page</Button>
            </Group>
          )}
        </Stack>
      )}
      <CopyOutputButton value={text} label="Copy output" />
    </>
  )
}

const SCORE_LABELS: ReadonlyArray<readonly [keyof DecisionScoresDto, string]> = [
  ['reach', 'Reach'],
  ['externalContract', 'External contract'],
  ['data', 'Data'],
  ['rollbackAtRelease', 'Rollback at release'],
  ['reversalAfterMonths', 'Reversal after months'],
  ['exposure', 'Exposure'],
]

/** The decision fields worth showing: null when the execution recorded none (other kinds, older rows). */
function decisionFields(decision: NodeDecisionDto | null | undefined): NodeDecisionDto | null {
  if (!decision) return null
  const shown = Boolean(decision.changeKind) || Boolean(decision.scores) || Boolean(decision.categories?.length) || Boolean(decision.selectedChecks?.length) || Boolean(decision.answers?.length) || Boolean(decision.candidates?.length)
  return shown ? decision : null
}

/** CARD-2180: a null `selected` omits the word. A shadow check that was chosen says `shadow selected`. */
function candidateStatus(candidate: DecisionCandidateDto): string | null {
  if (candidate.selected == null) return null
  if (candidate.selected) return 'selected'
  if (candidate.shadowSelected) return 'shadow selected'
  if (candidate.shadow) return 'not selected · shadow'
  return 'not selected'
}

function formatProbability(value: number | null | undefined): string {
  return value == null ? 'unavailable' : value.toLocaleString(undefined, { style: 'percent', maximumFractionDigits: 2 })
}

/** GitHub #156 follow-up: a probability or distance as a plain number to three places (0.6, 0.625, -0.025). */
function formatPlain(value: number): string {
  return String(Number(value.toFixed(3)))
}

function DecisionFields({ decision, runId }: { decision: NodeDecisionDto; runId?: string }) {
  const { changeKind, scores, categories, selectedChecks, answers, candidates, candidatesOmitted } = decision
  return (
    <Stack gap={4} role="group" aria-label="Decision fields">
      {changeKind && (
        <Text size="xs">
          <Text span size="xs" c="dimmed">Change kind </Text>
          <Text span size="xs" ff="monospace" fw={600} data-field="change-kind">{changeKind}</Text>
        </Text>
      )}
      {scores && (
        <Box>
          <Text size="xs" c="dimmed">Scores (1-5)</Text>
          <Table aria-label="Scores" fz="xs" verticalSpacing={1} withRowBorders={false} style={{ tableLayout: 'fixed' }}>
            <Table.Tbody>
              {SCORE_LABELS.map(([key, label]) => (
                <Table.Tr key={key}>
                  <Table.Td>{label}</Table.Td>
                  <Table.Td w={40} ta="right" ff="monospace">{scores[key]}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Box>
      )}
      {categories && categories.length > 0 && (
        <Box>
          <Text size="xs" c="dimmed">Categories</Text>
          <Text component="ul" aria-label="Categories" my={0} pl="md" size="xs" style={WRAP_OUTPUT}>
            {categories.map((category, index) => <li key={index}>{category}</li>)}
          </Text>
        </Box>
      )}
      {answers && answers.length > 0 && (
        <Box>
          <Text size="xs" c="dimmed">Decision answers</Text>
          <Text component="ul" aria-label="Decision answers" my={0} pl="md" size="xs" style={WRAP_OUTPUT}>
            {answers.map((answer, index) => (
              <li key={index}>
                <strong>{answer.question}</strong>{' — '}{answer.refused ? 'Refused' : answer.value ?? 'No value'}
                {answer.provider && <div>{[answer.provider, answer.model].filter(Boolean).join(' / ')}</div>}
                <div>Confidence {formatProbability(answer.confidence)} · Threshold {formatProbability(answer.threshold)}</div>
                {answer.probabilities && (
                  <div>{Object.entries(answer.probabilities).map(([label, p]) => `${label} ${formatProbability(p)}`).join(' · ')}</div>
                )}
                {answer.sampling && (
                  <div data-field="samples">
                    Samples ({answer.sampling.aggregate}):{' '}
                    {answer.sampling.samples.map((s) => (s.refused ? 'refused' : s.score ?? s.value ?? '—')).join(' · ')}
                    {' → '}{answer.sampling.aggregateValue ?? '—'}
                    {answer.sampling.flipped ? ' · flipped' : ''}
                    {answer.sampling.highVariance ? ` · spread ${answer.sampling.spread} > ${answer.sampling.varianceThreshold ?? 0}` : ''}
                    {answer.sampling.firstEntry ? ' · first entry only' : ''}
                    {answer.sampling.routeOutcome ? ` · ${answer.sampling.routeOutcome}` : ''}
                  </div>
                )}
                {answer.margin && (
                  <div data-field="gate-margin">
                    Gate {answer.margin.gate}: p {formatPlain(answer.margin.probability)} vs cut-off{' '}
                    {formatPlain(answer.margin.cutoff)} ({answer.margin.distance >= 0 ? '+' : ''}{formatPlain(answer.margin.distance)})
                    {answer.margin.uncertain ? ` · uncertain (margin ${formatPlain(answer.margin.margin ?? 0)})` : ''}
                    {answer.margin.outcome ? ` · ${answer.margin.outcome}` : ''}
                  </div>
                )}
                {answer.escalated && <div>Escalated</div>}
                {answer.escalations.map((step, stepIndex) => (
                  <div key={stepIndex} data-field="escalation">
                    {step.fromProvider} → {step.toProvider}
                    {step.reason
                      ? ` · ${step.reason}`
                      : ` · Confidence ${formatProbability(step.confidence)} · Threshold ${formatProbability(step.threshold)}`}
                  </div>
                ))}
              </li>
            ))}
          </Text>
        </Box>
      )}
      {candidates && candidates.length > 0 ? (
        <Box>
          <Text size="xs" c="dimmed">Check selection</Text>
          <Text component="ul" aria-label="Check selection" my={0} pl="md" size="xs" style={WRAP_OUTPUT}>
            {candidates.map((candidate, index) => {
              const status = candidateStatus(candidate)
              return (
                <li key={index}>
                  <CheckLink checkId={candidate.id} runId={runId} title={candidate.title} />
                  {candidate.title ? ` · ${candidate.title}` : ''}
                  {status ? ` ${status}` : ''}
                  {candidate.probability != null ? ` p ${formatProbability(candidate.probability)}` : ''}
                  {candidate.reason ? <div>{candidate.reason}</div> : null}
                </li>
              )
            })}
          </Text>
          {candidatesOmitted != null && candidatesOmitted > 0 && (
            <Text size="xs">{candidatesOmitted} more rejected checks are on the execution output</Text>
          )}
        </Box>
      ) : selectedChecks && selectedChecks.length > 0 && (
        <Box>
          <Text size="xs" c="dimmed">Selected checks</Text>
          <Text component="ul" aria-label="Selected checks" my={0} pl="md" size="xs" style={WRAP_OUTPUT}>
            {selectedChecks.map((check, index) => (
              <li key={index}>
                {/* GitHub #202: the id links to the check's page, with a hover card naming why this run selected it. */}
                <CheckLink checkId={check.id} runId={runId} title={check.title} />
                {check.title ? ` · ${check.title}` : ''}
                {check.layer ? ` (${check.layer})` : ''}
                {check.derivedFrom ? ` · from ${check.derivedFrom}` : ''}
              </li>
            ))}
          </Text>
        </Box>
      )}
    </Stack>
  )
}

/** The approval fields worth showing (GitHub #117, CARD-2180): null when the execution recorded none of them. */
function approvalFields(approval: NodeApprovalDto | null | undefined): NodeApprovalDto | null {
  if (!approval) return null
  const shown = Boolean(approval.rationale) || Boolean(approval.facts?.length) || Boolean(approval.factNotes?.length)
    || typeof approval.required === 'boolean' || Boolean(approval.policySource)
    || Boolean(approval.reasons?.length) || Boolean(approval.notChecked?.length)
  return shown ? approval : null
}

/** GitHub #117: why no person was needed, in the organisation's terms, and the facts that said so. */
function ApprovalFields({ approval }: { approval: NodeApprovalDto }) {
  const { rationale, facts, factNotes, required, reasons, notChecked, policySource } = approval
  return (
    <Stack gap={4} role="group" aria-label="Approval rationale">
      {typeof required === 'boolean' && (
        <Text size="xs" data-field="human-required">{required ? 'Human required' : 'No human required'}</Text>
      )}
      {policySource ? <Text size="xs">Policy {policySource}</Text> : null}
      {reasons && reasons.length > 0 && (
        <Box>
          <Text size="xs" c="dimmed">Reasons</Text>
          <Text component="ul" aria-label="Reasons" my={0} pl="md" size="xs" style={WRAP_OUTPUT}>
            {reasons.map((reason, index) => <li key={index}>{reason}</li>)}
          </Text>
        </Box>
      )}
      {notChecked && notChecked.length > 0 && (
        <Box>
          <Text size="xs" c="dimmed">Not checked</Text>
          <Text component="ul" aria-label="Not checked" my={0} pl="md" size="xs" style={WRAP_OUTPUT}>
            {notChecked.map((item, index) => <li key={index}>{item}</li>)}
          </Text>
        </Box>
      )}
      {rationale && (
        <Box>
          <Text size="xs" c="dimmed">Rationale</Text>
          <Text size="xs" style={WRAP_OUTPUT} data-field="rationale">{rationale}</Text>
        </Box>
      )}
      {facts && facts.length > 0 && (
        <Box>
          <Text size="xs" c="dimmed">Facts</Text>
          <Table aria-label="Facts" fz="xs" verticalSpacing={1} withRowBorders={false} style={{ tableLayout: 'fixed' }}>
            <Table.Tbody>
              {facts.map((fact) => (
                <Table.Tr key={fact.key}>
                  <Table.Td w={130} ff="monospace" c="dimmed">{fact.key}</Table.Td>
                  <Table.Td style={WRAP_OUTPUT}>{fact.values.join(', ')}</Table.Td>
                  <Table.Td w={90} c="dimmed" ta="right">{fact.source}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Box>
      )}
      {factNotes && factNotes.length > 0 && (
        <Text component="ul" aria-label="Fact notes" my={0} pl="md" size="xs" c="danger.4" style={WRAP_OUTPUT}>
          {factNotes.map((note, index) => <li key={index}>{note}</li>)}
        </Text>
      )}
    </Stack>
  )
}

/**
 * The blocks a Prompt node was given, from its pinned parameters: `input.<id>` for each declared producer, then
 * `context.<key>` for each run fact it opts into (`diff`, `findings`).
 */
function promptInputs(def: WorkflowNodeDto): string[] {
  const strings = (value: unknown) => (Array.isArray(value) ? value.filter((id): id is string => typeof id === 'string') : [])
  return [...strings(def.params.inputs).map((id) => `input.${id}`), ...strings(def.params.context).map((key) => `context.${key}`)]
}

/**
 * A Prompt execution, read-only (GH-63): the named input blocks it was given, the parsed output values and
 * every chain call's metadata. Only these are stored; the prompt and the model's raw response are not.
 */
function PromptFields({ prompt, inputs, continued }: { prompt: NodePromptDto; inputs: string[]; continued: boolean }) {
  return (
    <Stack gap={4} role="group" aria-label="Prompt execution">
      {inputs.length > 0 && (
        <Box>
          <Text size="xs" c="dimmed">Input blocks</Text>
          <Text component="ul" aria-label="Input blocks" my={0} pl="md" size="xs" ff="monospace" style={WRAP_OUTPUT}>
            {inputs.map((block, index) => <li key={index}>{block}</li>)}
          </Text>
        </Box>
      )}
      {prompt.failureReason && (
        <Text size="xs" c="danger.4" style={WRAP_OUTPUT} data-field="failure-reason">Failed: {prompt.failureReason}</Text>
      )}
      {continued && <Text size="xs" fw={600} data-field="fallback">Continued: legacy body used.</Text>}
      {prompt.fields && prompt.fields.length > 0 && (
        <Box>
          <Text size="xs" c="dimmed">Parsed output</Text>
          <Table aria-label="Parsed output" fz="xs" verticalSpacing={1} withRowBorders={false} style={{ tableLayout: 'fixed' }}>
            <Table.Tbody>
              {prompt.fields.map((field) => (
                <Table.Tr key={field.key}>
                  <Table.Td w={110} ff="monospace" c="dimmed">{field.key}</Table.Td>
                  <Table.Td style={WRAP_OUTPUT}>{field.value}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Box>
      )}
      {prompt.attempts.length > 0 && (
        <Box style={{ overflowX: 'auto' }}>
          <Text size="xs" c="dimmed">Calls</Text>
          <Table aria-label="Prompt calls" fz="xs" verticalSpacing={1} style={{ whiteSpace: 'nowrap' }}>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>Provider</Table.Th>
                <Table.Th>Model</Table.Th>
                <Table.Th>Outcome</Table.Th>
                <Table.Th ta="right">Tokens</Table.Th>
                <Table.Th ta="right">Cost</Table.Th>
                <Table.Th ta="right">Latency</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {prompt.attempts.map((call, index) => (
                <Table.Tr key={index}>
                  <Table.Td>{call.provider}</Table.Td>
                  <Table.Td ff="monospace">{call.model ?? '—'}</Table.Td>
                  <Table.Td>{call.outcome}</Table.Td>
                  <Table.Td ta="right" ff="monospace">{fmtTokens(call.inputTokens)}/{fmtTokens(call.outputTokens)}</Table.Td>
                  <Table.Td ta="right" ff="monospace" title={call.costBasis}>${call.costUsd.toFixed(4)}</Table.Td>
                  <Table.Td ta="right" ff="monospace">{(call.latencyMs / 1000).toFixed(1)}s</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Box>
      )}
      <Text size="xs" c="dimmed" fs="italic">No raw prompt or response is stored.</Text>
    </Stack>
  )
}

/** GitHub #172: the most plan ledger rows the panel lists before "show all". */
const PLAN_LEDGER_PREVIEW = 25

/**
 * GitHub #172: the context plan's ledger: every file with what the shared reviewer pack holds of it (full, snippet, summary or
 * skip), why, the tokens it costs and the rule or model that chose it.
 */
function ContextPlanFields({ plan }: { plan: ContextPlanDto }) {
  const [all, setAll] = useState(false)
  const rows = all ? plan.planLedger : plan.planLedger.slice(0, PLAN_LEDGER_PREVIEW)
  const count = (d: string) => plan.planLedger.filter((e) => e.decision === d).length
  return (
    <Stack gap={4} role="group" aria-label="Context plan">
      <Text size="xs" c="dimmed" data-field="plan-totals">
        {`${plan.mode}: ${count('Full')} full · ${count('Snippet')} snippet · ${count('Summary')} summary · ${count('Skip')} skip · shared ${fmtTokens(plan.sharedTokens)} of ${fmtTokens(plan.budgetTokens)} tokens`}
      </Text>
      {plan.budget && plan.budget.groups > 0 && (
        <Text size="xs" c="dimmed" data-field="plan-extra" style={WRAP_OUTPUT}>
          {`Expected extra per run: +${fmtTokens(plan.sharedTokens)} tokens × ${plan.budget.groups} ${plan.budget.groups === 1 ? 'group' : 'groups'} = ${fmtTokens(plan.sharedTokens * plan.budget.groups)} if each group writes it to the prompt cache`
            + (plan.budget.tokens < plan.budget.sharedTokenBudget
              ? ` · budget ${fmtTokens(plan.budget.tokens)} = RunTokenBudget ${fmtTokens(plan.budget.runTokenBudget)} / ${plan.budget.expectedWrites} expected cache writes`
              : '')}
        </Text>
      )}
      {plan.modelNote && <Text size="xs" c="dimmed" style={WRAP_OUTPUT}>{`Model: ${plan.modelNote}`}</Text>}
      <Box style={{ overflowX: 'auto' }}>
        <Table aria-label="Plan ledger" fz="xs" verticalSpacing={1} style={{ tableLayout: 'fixed' }}>
          <Table.Thead>
            <Table.Tr>
              <Table.Th w={64}>Decision</Table.Th>
              <Table.Th>File and reason</Table.Th>
              <Table.Th w={56} ta="right">Tokens</Table.Th>
              <Table.Th w={110}>By</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {rows.map((e) => (
              <Table.Tr key={e.path} data-decision={e.decision}>
                <Table.Td>{e.decision.toLowerCase()}</Table.Td>
                <Table.Td style={WRAP_OUTPUT}>
                  <Text size="xs" ff="monospace" span>{e.path}</Text>
                  <Text size="xs" c="dimmed" span>{` (${e.class.toLowerCase()}, ${e.role}): ${e.reason}`}</Text>
                </Table.Td>
                <Table.Td ta="right" ff="monospace">{fmtTokens(e.tokens)}</Table.Td>
                <Table.Td ff="monospace" style={WRAP_OUTPUT}>{e.by}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Box>
      {plan.planLedger.length > PLAN_LEDGER_PREVIEW && (
        <Button size="compact-xs" variant="subtle" onClick={() => setAll(!all)}>
          {all ? 'Show fewer' : `Show all ${plan.planLedger.length} files`}
        </Button>
      )}
    </Stack>
  )
}

/** The summary's lead-in before its reasons (`Waiting on a human decision (@org/team)`, `A human must approve`). */
function summaryHeadline(body: string): string {
  const first = body.split('\n')[0] ?? ''
  const colon = first.indexOf(': ')
  return colon > 0 ? first.slice(0, colon) : 'Reasons'
}

function ExecutionOutput({ execution, current, runId, inputs }: { execution: NodeExecutionDto; current: boolean; runId?: string; inputs: string[] }) {
  const body = summaryWithoutLegacyWarnings(execution)
  const warnings = execution.warnings ?? []
  const decision = decisionFields(execution.decision)
  const prompt = execution.prompt ?? null
  const approval = approvalFields(execution.approval)
  const plan = execution.contextPlan ?? null
  // GitHub #227: an approval or gate execution's reasons as a list with check links and titles; its text stays one click away.
  const reasons = execution.reasonDetails ?? []
  const [showText, setShowText] = useState(false)
  const hasBody = body.length > OUTPUT_PAGE_SIZE || body.trim().length > 0
  if (!hasBody && warnings.length === 0 && !decision && !prompt && !approval && !plan && reasons.length === 0) return null

  return (
    <Paper withBorder p="xs" style={{
      background: 'var(--mantine-color-default)',
      color: 'var(--mantine-color-text)',
      overflowWrap: 'anywhere',
    }}>
      <Text size="xs" fw={600} c={current ? undefined : 'dimmed'} mb={4}>
        it{execution.iteration}{execution.itemKey ? ` · ${execution.itemKey}` : ''}
      </Text>
      {decision && <Box mb={hasBody || warnings.length > 0 ? 'xs' : 0}><DecisionFields decision={decision} runId={runId} /></Box>}
      {approval && <Box mb={hasBody || warnings.length > 0 ? 'xs' : 0}><ApprovalFields approval={approval} /></Box>}
      {plan && <Box mb={hasBody || warnings.length > 0 ? 'xs' : 0}><ContextPlanFields plan={plan} /></Box>}
      {prompt && (
        <Box mb={hasBody || warnings.length > 0 ? 'xs' : 0}>
          <PromptFields prompt={prompt} inputs={inputs} continued={execution.status === 'FailedContinued'} />
        </Box>
      )}
      {reasons.length > 0 && (
        <Box mb={hasBody || warnings.length > 0 ? 'xs' : 0} data-testid="execution-reasons">
          <Text size="xs" fw={600} mb={2}>
            {summaryHeadline(body)}
          </Text>
          <GateReasonList reasons={reasons} runId={runId} color="pink.4" />
          {hasBody && (
            <Button variant="subtle" size="compact-xs" mt={4} onClick={() => setShowText(!showText)}>
              {showText ? 'Hide text output' : 'Show text output'}
            </Button>
          )}
        </Box>
      )}
      {hasBody && (reasons.length === 0 || showText) && (runId && execution.summaryTruncated
        ? <ServerSummaryOutput runId={runId} execution={execution} preview={summaryPreview(body)} />
        : <SummaryOutput text={body} preview={summaryPreview(body)} readPage={(page) => outputPage(body, page)} />)}
      {warnings.length > 0 && (
        <Box mt={hasBody ? 'xs' : 0} className={classes.warnings}>
          <Group gap={4} mb={2}>
            <TbAlertTriangle size={14} aria-hidden="true" />
            <Text size="xs" fw={700}>Warnings</Text>
          </Group>
          <Text component="ul" aria-label="Warnings" my={0} pl="md" size="xs" style={WRAP_OUTPUT}>
            {warnings.map((warning, index) => <li key={index}>{warning}</li>)}
          </Text>
        </Box>
      )}
    </Paper>
  )
}

/**
 * What a step is, its parameters, and every execution of it in this run: fan-out executions are
 * grouped by `itemKey` within each iteration, and each shows the outgoing `outcome` it took.
 */
export function NodeSidePanel({
  def,
  runId,
  execs,
  iteration,
  now,
  policy,
  policyPending,
  policyUnavailable,
  draftFields,
  headingRef,
}: {
  def: WorkflowNodeDto
  /** The run the executions belong to: needed to read stored output from the server. */
  runId?: string
  execs: NodeExecutionDto[]
  iteration: number
  now: number
  policy?: WorkflowNodePolicyDto
  policyPending: boolean
  policyUnavailable: boolean
  draftFields?: ReactNode
  headingRef?: Ref<HTMLHeadingElement>
}) {
  const kind = NODE_KIND_META[def.kind]
  const params = Object.entries(def.params)
  const showItem = execs.some((e) => e.itemKey)
  const showOutcome = execs.some((e) => e.outcome)
  const inputs = def.kind === 'Prompt' ? promptInputs(def) : []
  const rows = [...execs].sort((a, b) => a.iteration - b.iteration || (a.itemKey ?? '').localeCompare(b.itemKey ?? ''))
  // The panel shows one step, or one agent of a fan-out step: the download takes the same executions by step and item.
  const items = new Set(execs.map((e) => e.itemKey))
  const item = items.size === 1 ? [...items][0] : null
  const downloadLabel = `${def.id}${item ? ` · ${item}` : ''}${execs.length > 1 ? ` (${execs.length} executions)` : ''}`
  return (
    <Stack gap="sm" miw={0} style={{ overflowWrap: 'anywhere' }}>
      <Box>
        <Group gap={6}>
          <Badge size="sm" color={kind.color} variant="light">
            {kind.label}
          </Badge>
          <Text component="h3" fw={700} tabIndex={-1} ref={headingRef}>{def.id}</Text>
          {def.run && (
            <Text size="xs" ff="monospace" c="dimmed">
              run: {def.run}
            </Text>
          )}
          {runId && execs.length > 0 && (
            <Box ml="auto">
              <ReviewDownloadMenu runId={runId} target={{ nodes: [def.id], item }} label={downloadLabel} testId="review-node-download" />
            </Box>
          )}
        </Group>
        {draftFields ? null : def.description ? (
          <Text size="sm" mt={4}>
            {def.description}
          </Text>
        ) : (
          <Text size="xs" c="warning.4" mt={4}>
            No description.
          </Text>
        )}
      </Box>
      {draftFields}
      {params.length > 0 && (
        <Box>
          <SectionLabel>{draftFields ? 'Pinned parameters' : 'Parameters'}</SectionLabel>
          <Table fz="xs" verticalSpacing={2} withRowBorders={false} style={{ tableLayout: 'fixed' }}>
            <Table.Tbody>
              {params.map(([k, v]) => (
                <Table.Tr key={k}>
                  <Table.Td w={90} c="dimmed">
                    {k}
                  </Table.Td>
                  <Table.Td>
                    <Code fz={11} style={WRAP_OUTPUT}>{paramText(v)}</Code>
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Box>
      )}
      {(policyPending || policyUnavailable || policy?.onFailure || policy?.gatesOff || policy?.chain) && (
        <Box>
          <SectionLabel right={<Text size="xs" c="dimmed">Current settings</Text>}>
            {draftFields ? 'Pinned revision policy' : 'Effective policy'}
          </SectionLabel>
          {policyPending && <Text size="xs" c="dimmed">Loading current server policy…</Text>}
          {policyUnavailable && <Text size="xs" c="dimmed">Could not load current server policy.</Text>}
          {policy?.onFailure && (
            <Text size="xs" data-testid="review-node-on-failure">
              On failure · {policy.onFailure.value} · {POLICY_SOURCE[policy.onFailure.source]}
            </Text>
          )}
          {policy?.gatesOff && (
            <Text size="xs">
              Gate · {policy.gatesOff.value ? 'off' : 'on'} · {POLICY_SOURCE[policy.gatesOff.source]}
            </Text>
          )}
          {policy?.chain && (
            <Text size="xs">Chain · {policy.chain.value} · {POLICY_SOURCE[policy.chain.source]}</Text>
          )}
        </Box>
      )}
      <Box>
        <SectionLabel right={<Text size="xs" c="dimmed">{execs.length}</Text>}>Executions</SectionLabel>
        {execs.length === 0 ? (
          <Text size="xs" c="dimmed">
            Not reached in this run.
          </Text>
        ) : (
          <>
            <Box
              role="region"
              aria-label="Execution history"
              tabIndex={0}
              className={classes.executionHistory}
              style={{
                '--execution-history-focus-color': 'var(--mantine-color-text)',
                overflowX: 'auto',
                maxWidth: '100%',
                maxHeight: 420,
              }}
            >
              <Table fz="xs" verticalSpacing={3} w="max-content" miw="100%" style={{ whiteSpace: 'nowrap' }}>
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>It</Table.Th>
                    {showItem && <Table.Th>Item</Table.Th>}
                    <Table.Th>Status</Table.Th>
                    {showOutcome && <Table.Th>Took</Table.Th>}
                    <Table.Th>Model</Table.Th>
                    <Table.Th ta="right">Tokens</Table.Th>
                    <Table.Th ta="right">Cost</Table.Th>
                    <Table.Th ta="right">Time</Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {rows.map((e) => (
                    <ExecRow key={e.id} e={e} runId={runId} current={e.iteration === iteration} now={now} showItem={showItem} showOutcome={showOutcome} />
                  ))}
                </Table.Tbody>
              </Table>
            </Box>
            <Stack gap={6} mt={6}>
              {rows.filter((e) => e.summary || e.warnings?.length || decisionFields(e.decision) || e.prompt || approvalFields(e.approval)).map((e) => (
                <ExecutionOutput key={e.id} execution={e} current={e.iteration === iteration} runId={runId} inputs={inputs} />
              ))}
            </Stack>
            {runId && <ExecutionRawArtifacts runId={runId} executions={rows} />}
          </>
        )}
      </Box>
    </Stack>
  )
}

const POLICY_SOURCE: Record<WorkflowPolicySource, string> = {
  InstanceOverride: 'Instance override',
  RepoRule: 'Repository rule',
  WorkflowRevision: 'Workflow revision',
  StepDefault: 'Step default',
}

const SEVERITY_META: Record<DiagnosticSeverity, { label: string; plural: string; color: string }> = tolerant(
  {
    Error: { label: 'error', plural: 'errors', color: 'danger' },
    Warning: { label: 'warning', plural: 'warnings', color: 'warning' },
  },
  (value) => ({ label: value, plural: value, color: 'gray' }),
)

function DiagnosticRow({ d, nodeIds, onFocus }: {
  d: WorkflowDiagnosticDto
  nodeIds: ReadonlySet<string>
  onFocus: (diagnostic: WorkflowDiagnosticDto, target: string) => void
}) {
  const edgeTarget = d.edge ? [d.edge.to, d.edge.from].find((id) => nodeIds.has(id)) : undefined
  return (
    <Box py={2}>
      <Text size="xs" c={`${SEVERITY_META[d.severity].color}.4`}>
        <Text span ff="monospace" size="xs">
          {d.code}
        </Text>{' '}
        {d.message}
      </Text>
      <Group gap={4}>
        {edgeTarget && (
          <Button size="compact-xs" variant="subtle" onClick={() => onFocus(d, edgeTarget)}>
            {d.edge?.from} → {d.edge?.to}
          </Button>
        )}
        {d.edge && !edgeTarget && <Text size="xs" c="dimmed">{d.edge.from} → {d.edge.to}</Text>}
        {[...new Set(d.nodeIds)].map((id) => nodeIds.has(id) ? (
          <Button key={id} size="compact-xs" variant="subtle" onClick={() => onFocus(d, id)}>
            {id}
          </Button>
        ) : <Text key={id} size="xs" c="dimmed">{id}</Text>)}
      </Group>
    </Box>
  )
}

/**
 * Result of POST /api/review-workflows/validate for the graph on screen, errors first then
 * warnings (`severity`). Only errors make the graph invalid.
 */
export function ValidationPanel({ result, nodeIds, onFocus }: {
  result: WorkflowValidationDto
  nodeIds: ReadonlySet<string>
  onFocus: (diagnostic: WorkflowDiagnosticDto, target: string) => void
}) {
  const groups = (['Error', 'Warning'] as const).map((severity) => ({ severity, items: result.diagnostics.filter((d) => d.severity === severity) }))
  return (
    <Paper withBorder p="xs" radius="md">
      <SectionLabel right={<Badge size="xs" color={result.valid ? 'success' : 'danger'}>{result.valid ? 'valid' : 'invalid'}</Badge>}>Validation</SectionLabel>
      {result.diagnostics.length === 0 && (
        <Text size="xs" c="dimmed">
          No diagnostics: every cycle has a gate, a wait, or an iteration limit.
        </Text>
      )}
      {groups
        .filter((g) => g.items.length > 0)
        .map((g) => (
          <Box key={g.severity} mt={4}>
            <Badge size="xs" variant="light" color={SEVERITY_META[g.severity].color}>
              {g.items.length} {g.items.length === 1 ? SEVERITY_META[g.severity].label : SEVERITY_META[g.severity].plural}
            </Badge>
            {g.items.map((d, i) => (
              <DiagnosticRow key={`${d.code}:${i}`} d={d} nodeIds={nodeIds} onFocus={onFocus} />
            ))}
          </Box>
        ))}
    </Paper>
  )
}
