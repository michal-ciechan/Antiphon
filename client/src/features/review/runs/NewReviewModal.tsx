import { PrRef } from '../../../shared/PrRef'
import {
  Alert,
  Anchor,
  Badge,
  Box,
  Button,
  Checkbox,
  Code,
  Group,
  Loader,
  Modal,
  NumberInput,
  SegmentedControl,
  Stack,
  Text,
  TextInput,
  Textarea,
  ThemeIcon,
  Tooltip,
  UnstyledButton,
} from '@mantine/core'
import { Fragment, useEffect, useState, type ReactNode } from 'react'
import {
  TbAlertTriangle,
  TbArrowLeft,
  TbArrowRight,
  TbChevronRight,
  TbCircleCheck,
  TbCircleX,
  TbFolder,
  TbGitPullRequest,
  TbHelpCircle,
  TbHistory,
  TbInfoCircle,
  TbLink,
  TbMinus,
  TbSparkles,
} from 'react-icons/tb'
import { useNavigate } from 'react-router'
import { getApiFieldErrors } from '../../../api/client'
import type {
  CreateReviewRunRequest,
  ReviewHost,
  ReviewIntakeAiDto,
  ReviewIntakeConfidence,
  ReviewIntakePullRequestState,
  ReviewIntakeResolutionDto,
  ReviewIntakeStepOutcome,
  ReviewIntakeTitleSource,
} from '../../../api/reviewEngine'
import { ReviewProblemText } from '../components/ReviewProblem'
import { parsePolicyObject } from '../policy/policyJson'
import { reviewProblem, runExistsForHead } from '../reviewErrors'
import { fmtCost, fmtCostExact } from '../reviewFormat'
import { useCreateReviewRun, useResolveReviewIntake } from '../useReview'

/** The server's validation keys (`repo`, `prNumber`, `baseSha`, `text`) matched without regard to case. */
function fieldError(fields: Record<string, string>, name: string): string | undefined {
  return Object.entries(fields).find(([key]) => key.toLowerCase() === name.toLowerCase())?.[1]
}

const hostName = (url: string) => url.replace(/^https?:\/\//, '').replace(/\/$/, '')

// ---------------------------------------------------------------- the result

const STATE_COLOR: Record<ReviewIntakePullRequestState, string> = { Open: 'success', Draft: 'gray', Merged: 'violet', Closed: 'danger' }
const CONFIDENCE_COLOR: Record<ReviewIntakeConfidence, string> = { High: 'success', Medium: 'warning', Low: 'gray' }

const STEP_ICON: Record<ReviewIntakeStepOutcome, { icon: ReactNode; color: string }> = {
  Matched: { icon: <TbCircleCheck size={15} />, color: 'var(--mantine-color-success-5)' },
  NoMatch: { icon: <TbMinus size={15} />, color: 'var(--mantine-color-dimmed)' },
  Failed: { icon: <TbCircleX size={15} />, color: 'var(--mantine-color-danger-5)' },
  Info: { icon: <TbInfoCircle size={15} />, color: 'var(--mantine-color-active-4)' },
}

function headline(result: ReviewIntakeResolutionDto): string {
  if (result.status === 'Ambiguous') return 'More than one match'
  if (result.kind === 'GitHubPullRequest') return result.enterprise ? 'GitHub Enterprise pull request' : 'GitHub pull request'
  if (result.kind === 'LocalFolder') return 'Local folder'
  return 'Could not work out what this is'
}

function titleNote(source: ReviewIntakeTitleSource, ai: ReviewIntakeAiDto | null): string {
  if (source === 'PullRequest') return 'From the pull request.'
  if (source === 'Ai') return `Written by AI${ai ? ` (${ai.model})` : ''} from the branch, commits and diff.`
  if (source === 'HeadCommit') return 'From the head commit.'
  return 'No title was found. Add one, or leave it empty.'
}

function Mono({ children }: { children: ReactNode }) {
  return (
    <Text span size="sm" ff="monospace" style={{ overflowWrap: 'anywhere' }}>
      {children}
    </Text>
  )
}

/** The parsed values as label and value pairs. `null` values are left out. */
function facts(result: ReviewIntakeResolutionDto): [string, ReactNode][] {
  const rows: [string, ReactNode | null][] = []
  // top-level `repo` and `prNumber` are set whenever they were parsed, also when there is no `request`
  const repo = result.repo ?? result.request?.repo ?? null
  const prNumber = result.prNumber ?? result.request?.prNumber ?? null
  if (result.kind === 'LocalFolder') {
    const local = result.local
    rows.push(
      [
        'Folder',
        local ? (
          <>
            <Mono>{local.folder}</Mono>
            <Text span size="xs" c="dimmed" ml={8}>
              on the server
            </Text>
          </>
        ) : null,
      ],
      ['Repository', repo],
      ['Branch', local ? <Mono>{local.branch}</Mono> : null],
      ['Compared with', local ? <Mono>{local.compareTo}</Mono> : null],
      ['Commits', local ? `${local.ahead} ahead, ${local.behind} behind` : null],
      [
        'Uncommitted',
        local ? (
          local.uncommittedFiles > 0 ? (
            <>
              {local.uncommittedFiles} {local.uncommittedFiles === 1 ? 'file' : 'files'}
              <Text span size="xs" c="dimmed" ml={8}>
                not included in the review
              </Text>
            </>
          ) : (
            'None'
          )
        ) : null,
      ],
    )
  } else {
    rows.push(
      [
        'Host',
        result.hostUrl ? (
          <Group gap={8} wrap="nowrap">
            <span>{hostName(result.hostUrl)}</span>
            {result.enterprise && (
              <Badge size="xs" variant="light" color="active" radius="sm" tt="none">
                Enterprise Server
              </Badge>
            )}
          </Group>
        ) : null,
      ],
      ['Repository', repo],
      // GitHub #286: the pull request as a link, on the host the link or the repo resolved to.
      ['Pull request', prNumber && repo ? (
        <PrRef repo={repo} number={prNumber} url={result.hostUrl ? `${result.hostUrl.replace(/\/$/, '')}/${repo}/pull/${prNumber}` : null} full dimmed={false} />
      ) : null],
      ['Author', result.authorLogin],
      [
        'State',
        result.state ? (
          <Badge size="sm" variant="light" color={STATE_COLOR[result.state]} radius="sm" tt="none">
            {result.state}
          </Badge>
        ) : null,
      ],
      [
        'Branches',
        result.headRef && result.baseRef ? (
          <Group gap={6} wrap="wrap" align="center">
            <Mono>{result.headRef}</Mono>
            <TbArrowRight size={13} aria-label="into" />
            <Mono>{result.baseRef}</Mono>
          </Group>
        ) : null,
      ],
    )
  }
  return rows.filter((row): row is [string, ReactNode] => row[1] !== null)
}

const GRID = { display: 'grid', gridTemplateColumns: '112px minmax(0, 1fr)', columnGap: 12, rowGap: 6, alignItems: 'start' } as const

function Label({ children, pt }: { children: ReactNode; pt?: number }) {
  return (
    <Text size="sm" c="dimmed" pt={pt}>
      {children}
    </Text>
  )
}

function ReadBadges({ result }: { result: ReviewIntakeResolutionDto }) {
  if (result.source === 'Ai') {
    return (
      <Group gap={6} wrap="nowrap">
        <Tooltip label={result.ai ? `This read cost ${fmtCost(result.ai.costUsd)} (${fmtCostExact(result.ai.costUsd)})` : ''} disabled={!result.ai}>
          <Badge size="sm" variant="light" color="violet" radius="sm" tt="none" leftSection={<TbSparkles size={12} />}>
            Read by AI{result.ai ? ` · ${result.ai.model}` : ''}
          </Badge>
        </Tooltip>
        {result.ai && (
          <Badge size="sm" variant="outline" color={CONFIDENCE_COLOR[result.ai.confidence]} radius="sm" tt="none">
            {result.ai.confidence} confidence
          </Badge>
        )}
      </Group>
    )
  }
  if (result.kind === 'Unknown') return null
  return (
    <Badge size="sm" variant="light" color="gray" radius="sm" tt="none" leftSection={result.kind === 'LocalFolder' ? <TbFolder size={12} /> : <TbLink size={12} />}>
      {result.kind === 'LocalFolder' ? 'Folder path' : 'Known link'}
    </Badge>
  )
}

function IntakeResult({
  result,
  stale,
  title,
  onTitle,
  onPick,
  onOpenRun,
}: {
  result: ReviewIntakeResolutionDto
  /** the text has changed since this was read */
  stale: boolean
  title: string
  onTitle: (title: string) => void
  onPick: (text: string) => void
  onOpenRun: (runId: string) => void
}) {
  const tone = result.status === 'Resolved' ? 'success' : result.status === 'Ambiguous' ? 'warning' : 'danger'
  const icon =
    result.status === 'Ambiguous' ? (
      <TbHelpCircle size={16} />
    ) : result.kind === 'GitHubPullRequest' ? (
      <TbGitPullRequest size={16} />
    ) : result.kind === 'LocalFolder' ? (
      <TbFolder size={16} />
    ) : (
      <TbAlertTriangle size={16} />
    )
  const rows = facts(result)
  const edited = result.status === 'Resolved' && title !== (result.title ?? '')

  return (
    <Stack gap="sm" data-testid="review-intake-result" data-status={result.status} data-stale={stale || undefined}>
      {stale && (
        <Text size="xs" c="dimmed">
          The text has changed since this was read. Check it again.
        </Text>
      )}
      <Stack gap="sm" style={stale ? { opacity: 0.45, pointerEvents: 'none' } : undefined} aria-disabled={stale || undefined}>
        <Group justify="space-between" align="center" wrap="wrap" gap="xs">
          <Group gap={8} wrap="nowrap">
            <ThemeIcon variant="light" color={tone} size={26} radius="xl">
              {icon}
            </ThemeIcon>
            <Text fw={600} data-testid="review-intake-headline">
              {headline(result)}
            </Text>
          </Group>
          <ReadBadges result={result} />
        </Group>

        {/* the model's reason, unless the problem below already says it */}
        {result.ai && !result.problem?.includes(result.ai.reason) && (
          <Text size="xs" c="dimmed" data-testid="review-intake-ai-reason">
            {result.ai.reason}
          </Text>
        )}

        {(rows.length > 0 || result.status === 'Resolved') && (
          <Box style={GRID}>
            {rows.map(([label, value]) => (
              <Fragment key={label}>
                <Label>{label}</Label>
                <Box fz="sm" style={{ minWidth: 0, lineHeight: 1.55 }}>
                  {value}
                </Box>
              </Fragment>
            ))}
            {result.status === 'Resolved' && (
              <>
                <Label pt={4}>Title</Label>
                <TextInput
                  size="xs"
                  aria-label="Title"
                  data-testid="review-intake-title"
                  placeholder={result.kind === 'LocalFolder' ? "Defaults to the head commit's subject" : "Defaults to the pull request's title"}
                  value={title}
                  onChange={(e) => onTitle(e.currentTarget.value)}
                  disabled={stale}
                  description={edited ? 'Edited by you.' : titleNote(result.titleSource, result.titleAi)}
                  inputWrapperOrder={['label', 'input', 'description', 'error']}
                />
              </>
            )}
          </Box>
        )}

        {result.problem &&
          (result.status === 'Ambiguous' ? (
            <Text size="sm">{result.problem}</Text>
          ) : (
            <Alert color={result.status === 'Resolved' ? 'warning' : 'danger'} variant="light" py="xs" icon={<TbAlertTriangle size={16} />} data-testid="review-intake-problem">
              <Text size="sm">{result.problem}</Text>
            </Alert>
          ))}

        {result.candidates.length > 0 && (
          <Stack gap={6}>
            {result.candidates.map((candidate) => (
              <UnstyledButton
                key={candidate.text}
                onClick={() => onPick(candidate.text)}
                data-testid="review-intake-candidate"
                px="sm"
                py={8}
                style={{ border: '1px solid var(--mantine-color-default-border)', borderRadius: 'var(--mantine-radius-md)' }}
              >
                <Group justify="space-between" wrap="nowrap" gap="sm">
                  <Box style={{ minWidth: 0 }}>
                    <Group gap={8} wrap="wrap">
                      <Code>{candidate.text}</Code>
                      <Text size="sm" fw={600}>
                        {candidate.label}
                      </Text>
                    </Group>
                    <Text size="xs" c="dimmed" mt={2}>
                      {candidate.reason}
                    </Text>
                  </Box>
                  <TbChevronRight size={16} style={{ flexShrink: 0, color: 'var(--mantine-color-dimmed)' }} />
                </Group>
              </UnstyledButton>
            ))}
          </Stack>
        )}

        {result.existingRunId && (
          <Alert color="active" variant="light" py="xs" icon={<TbHistory size={16} />} data-testid="review-intake-existing">
            <Group justify="space-between" wrap="nowrap" gap="sm">
              <Text size="sm">This change already has a review run.</Text>
              <Button size="compact-xs" variant="light" color="active" onClick={() => onOpenRun(result.existingRunId!)} data-testid="review-intake-open-existing">
                Open the run
              </Button>
            </Group>
          </Alert>
        )}

        {result.steps.length > 0 && (
          <Stack gap={4} data-testid="review-intake-steps">
            <Text size="xs" fw={600} c="dimmed" tt="uppercase" style={{ letterSpacing: '0.04em' }}>
              How we read it
            </Text>
            {result.steps.map((s, i) => (
              <Group key={`${i}:${s.name}`} gap={8} wrap="nowrap" align="flex-start" data-outcome={s.outcome}>
                <Box style={{ color: STEP_ICON[s.outcome].color, lineHeight: 0, paddingTop: 2, flexShrink: 0 }}>{STEP_ICON[s.outcome].icon}</Box>
                <Text size="xs" style={{ minWidth: 0, overflowWrap: 'anywhere' }}>
                  <Text span inherit fw={600}>
                    {s.name}
                  </Text>
                  <Text span inherit c="dimmed">
                    {' · '}
                    {s.detail}
                  </Text>
                </Text>
              </Group>
            ))}
          </Stack>
        )}
      </Stack>
    </Stack>
  )
}

/**
 * GitHub #209: the server refused a second run on a head that already has one (409 `review_run_exists_for_head`). Shows that run and how
 * it ended, with "Open the run" and the explicit "Start a new run anyway" (the same request with `newRun: true`).
 */
function ExistingRunOnHead({
  error,
  pending,
  onOpenRun,
  onStartAnyway,
}: {
  error: unknown
  pending: boolean
  onOpenRun: (runId: string) => void
  onStartAnyway: () => void
}) {
  const existing = runExistsForHead(error)
  if (!existing) return null
  return (
    <Alert color="warning" variant="light" py="xs" icon={<TbHistory size={16} />} data-testid="review-intake-head-run">
      <Stack gap={6}>
        <Text size="sm">
          Head <Mono>{existing.headSha.slice(0, 7)}</Mono> already has review run <Mono>{existing.existingRunId.slice(0, 8)}</Mono> ({existing.existingOutcome}). A new run
          reviews the same commit again and spends again.
        </Text>
        <Group gap="xs">
          <Button size="compact-xs" variant="light" color="active" onClick={() => onOpenRun(existing.existingRunId)} data-testid="review-intake-head-run-open">
            Open the run
          </Button>
          <Button size="compact-xs" color="warning" loading={pending} onClick={onStartAnyway} data-testid="review-intake-new-run">
            Start a new run anyway
          </Button>
        </Group>
      </Stack>
    </Alert>
  )
}

/** What the box takes, shown until the first check. */
function AcceptedForms() {
  const rows: [string, string][] = [
    ['https://github.com/owner/repo/pull/123', 'A pull request link (github.com or GitHub Enterprise).'],
    ['owner/repo#123', 'The same, in short.'],
    ['C:\\src\\repo', 'A folder on the server, compared with origin/master.'],
    ['the refunds change by Alice', 'A few words. A small AI model finds the change.'],
  ]
  return (
    <Box data-testid="review-intake-forms" style={{ display: 'grid', gridTemplateColumns: 'max-content minmax(0, 1fr)', columnGap: 12, rowGap: 8, alignItems: 'baseline' }}>
      {rows.map(([example, note]) => (
        <Fragment key={example}>
          <Box>
            <Code>{example}</Code>
          </Box>
          <Text size="xs" c="dimmed">
            {note}
          </Text>
        </Fragment>
      ))}
    </Box>
  )
}

// ---------------------------------------------------------------- the fields form

interface FieldsInitial {
  host: ReviewHost
  repo: string
  prNumber: string | number
  baseRef: string
  headRef: string
  title: string
}

const EMPTY_FIELDS: FieldsInitial = { host: 'GitHub', repo: '', prNumber: '', baseRef: '', headRef: 'HEAD', title: '' }

/** The fields as the last check read them, so switching to the form loses nothing. */
function fieldsFrom(result: ReviewIntakeResolutionDto | null, title: string): FieldsInitial {
  if (!result) return EMPTY_FIELDS
  const request = result.request
  if (!request) {
    // not resolved: whatever was parsed still goes in (a pull request that was not found, a folder with nothing to review)
    if (!result.repo) return EMPTY_FIELDS
    const local = result.kind === 'LocalFolder'
    return {
      host: local ? 'Local' : 'GitHub',
      repo: result.repo,
      prNumber: result.prNumber ?? '',
      baseRef: local ? (result.baseRef ?? '') : '',
      headRef: local ? (result.headRef ?? 'HEAD') : 'HEAD',
      title: '',
    }
  }
  return {
    host: request.host,
    repo: request.repo,
    prNumber: request.prNumber ?? '',
    baseRef: request.baseSha ?? '',
    headRef: request.headSha ?? 'HEAD',
    // a pull request's own title is the server's default, so the field stays empty for it
    title: result.titleSource === 'PullRequest' && title === (result.title ?? '') ? '' : title,
  }
}

/** Manual intake: GitHub needs a PR number; Local needs a base ref and defaults head to HEAD. */
function FieldsForm({ initial, onDone, onBack }: { initial: FieldsInitial; onDone: () => void; onBack: () => void }) {
  const navigate = useNavigate()
  const create = useCreateReviewRun()
  const [host, setHost] = useState<ReviewHost>(initial.host)
  const [repo, setRepo] = useState(initial.repo)
  const [prNumber, setPrNumber] = useState<string | number>(initial.prNumber)
  const [baseRef, setBaseRef] = useState(initial.baseRef)
  const [headRef, setHeadRef] = useState(initial.headRef)
  const [title, setTitle] = useState(initial.title)
  const [dryRun, setDryRun] = useState(false)
  const [overridesText, setOverridesText] = useState('')
  const fields = getApiFieldErrors(create.error)

  const pr = typeof prNumber === 'number' ? prNumber : Number.parseInt(prNumber, 10)
  // CARD-2450: optional run-layer overrides; empty sends no field, anything but a JSON object blocks the submit
  const parsedOverrides = overridesText.trim() ? parsePolicyObject(overridesText) : null
  const overrides = parsedOverrides?.value ?? null
  const ready =
    repo.trim() !== '' && (host === 'GitHub' ? Number.isInteger(pr) && pr > 0 : baseRef.trim() !== '') && !parsedOverrides?.error
  const request: CreateReviewRunRequest = {
    host,
    repo: repo.trim(),
    ...(host === 'GitHub' ? { prNumber: pr } : { baseSha: baseRef.trim(), ...(headRef.trim() ? { headSha: headRef.trim() } : {}) }),
    ...(title.trim() ? { title: title.trim() } : {}),
    ...(dryRun ? { dryRun } : {}),
    ...(overrides ? { policyOverrides: overrides } : {}),
  }

  function submit(sent: CreateReviewRunRequest) {
    create.mutate(sent, {
      onSuccess: (run) => {
        onDone()
        navigate(`/reviews/${run.id}`)
      },
    })
  }

  return (
    <form
      data-testid="review-intake-form"
      onSubmit={(e) => {
        e.preventDefault()
        if (!ready) return
        submit(request)
      }}
    >
      <Stack gap="sm">
        <SegmentedControl
          size="xs"
          value={host}
          onChange={(v) => setHost(v as ReviewHost)}
          data={[
            { value: 'GitHub', label: 'GitHub PR' },
            { value: 'Local', label: 'Local git' },
          ]}
        />
        <TextInput
          size="xs"
          label="Repository"
          placeholder="owner/name"
          description={host === 'Local' ? 'A repo configured under Review:CodeHosts:Repos with its local path.' : undefined}
          required
          data-autofocus
          data-testid="review-intake-repo"
          value={repo}
          onChange={(e) => setRepo(e.currentTarget.value)}
          error={fieldError(fields, 'repo')}
        />
        {host === 'GitHub' ? (
          <NumberInput
            size="xs"
            label="PR number"
            placeholder="612"
            required
            min={1}
            allowDecimal={false}
            allowNegative={false}
            hideControls
            value={prNumber}
            onChange={setPrNumber}
            error={fieldError(fields, 'prNumber')}
          />
        ) : (
          <Group grow align="flex-start">
            <TextInput
              size="xs"
              label="Base ref"
              placeholder="main or a SHA"
              required
              data-testid="review-intake-base"
              value={baseRef}
              onChange={(e) => setBaseRef(e.currentTarget.value)}
              error={fieldError(fields, 'baseSha')}
            />
            <TextInput
              size="xs"
              label="Head ref"
              placeholder="HEAD"
              data-testid="review-intake-head"
              value={headRef}
              onChange={(e) => setHeadRef(e.currentTarget.value)}
              error={fieldError(fields, 'headSha')}
            />
          </Group>
        )}
        <TextInput
          size="xs"
          label="Title"
          placeholder={host === 'GitHub' ? "Defaults to the PR's title" : "Defaults to the head commit's subject"}
          value={title}
          onChange={(e) => setTitle(e.currentTarget.value)}
        />
        <Textarea
          size="xs"
          label="Policy overrides (JSON)"
          description="A JSON object merged as the run layer; the server applies the instance guards"
          placeholder='{"humanRequiredCategories":["auth"]}'
          autosize
          minRows={1}
          styles={{ input: { fontFamily: 'var(--mantine-font-family-monospace)' } }}
          data-testid="review-intake-policy-overrides"
          value={overridesText}
          onChange={(e) => setOverridesText(e.currentTarget.value)}
          error={parsedOverrides?.error ?? fieldError(fields, 'policyOverrides')}
        />
        <Text size="xs" c="dimmed">
          Antiphon reads the change through the code host, then runs the default workflow. Refresh on the run picks up new pushes.
        </Text>
        <ExistingRunOnHead
          error={create.error}
          pending={create.isPending}
          onOpenRun={(runId) => {
            onDone()
            navigate(`/reviews/${runId}`)
          }}
          onStartAnyway={() => create.variables && submit({ ...create.variables, newRun: true })}
        />
        <Group justify="space-between" gap="xs">
          <Anchor component="button" type="button" size="xs" onClick={onBack} data-testid="review-intake-back">
            <Group gap={4} wrap="nowrap">
              <TbArrowLeft size={12} />
              Back to the text box
            </Group>
          </Anchor>
          <Group gap="xs">
            <DryRunCheckbox checked={dryRun} onChange={setDryRun} />
            <Button size="xs" variant="subtle" color="gray" onClick={onDone}>
              Cancel
            </Button>
            <Button size="xs" type="submit" disabled={!ready} loading={create.isPending} data-testid="review-intake-submit">
              Start review
            </Button>
          </Group>
        </Group>
      </Stack>
    </form>
  )
}

// ---------------------------------------------------------------- text first

/** After this long a check is most likely with the model, so the wait says so. */
const SLOW_CHECK_MS = 900

function useSlow(pending: boolean): boolean {
  const [slow, setSlow] = useState(false)
  useEffect(() => {
    if (!pending) return
    const handle = setTimeout(() => setSlow(true), SLOW_CHECK_MS)
    return () => {
      clearTimeout(handle)
      setSlow(false)
    }
  }, [pending])
  return slow
}

/**
 * Text first: one box takes a pull request link, `owner/repo#123`, a folder on the server or a few
 * words. "Check" sends it to `POST /api/review-runs/resolve` and the answer is shown underneath:
 * what it is, how it was read, the parsed values and an editable title. Once the current text has a
 * Resolved answer the same button reads "Start review" and creates the run from the answer's
 * `request`. "Fill in the fields yourself" swaps to the fields form, prefilled from the last answer.
 */
function Intake({ onDone }: { onDone: () => void }) {
  const navigate = useNavigate()
  const resolve = useResolveReviewIntake()
  const create = useCreateReviewRun()
  const [mode, setMode] = useState<'text' | 'fields'>('text')
  const [text, setText] = useState('')
  /** the last answer, and the text it was for */
  const [read, setRead] = useState<{ text: string; result: ReviewIntakeResolutionDto } | null>(null)
  const [title, setTitle] = useState('')
  const [dryRun, setDryRun] = useState(false)
  const slow = useSlow(resolve.isPending)

  const current = text.trim()
  const fresh = read !== null && read.text === current && !resolve.isPending
  const ready = fresh && read.result.status === 'Resolved' && read.result.request !== null
  const textError = fieldError(getApiFieldErrors(resolve.error), 'text')

  function check(value: string) {
    const sent = value.trim()
    if (!sent) return
    resolve.mutate(sent, {
      onSuccess: (result) => {
        setRead({ text: sent, result })
        setTitle(result.title ?? '')
      },
    })
  }

  function start(result: ReviewIntakeResolutionDto) {
    if (!result.request) return
    const typed = title.trim()
    // the request already carries an AI or head-commit title; a pull request's own title is the server's default
    const keepDefault = result.titleSource === 'PullRequest' && typed === (result.title ?? '')
    const request: CreateReviewRunRequest = { ...result.request, title: typed && !keepDefault ? typed : undefined, ...(dryRun ? { dryRun } : {}) }
    submit(request)
  }

  function submit(request: CreateReviewRunRequest) {
    create.mutate(request, {
      onSuccess: (run) => {
        onDone()
        navigate(`/reviews/${run.id}`)
      },
    })
  }

  function primary() {
    if (resolve.isPending || create.isPending) return
    if (ready) start(read.result)
    else check(text)
  }

  if (mode === 'fields') {
    return <FieldsForm initial={fieldsFrom(read?.result ?? null, title)} onDone={onDone} onBack={() => setMode('text')} />
  }

  return (
    <form
      data-testid="review-intake-text-form"
      onSubmit={(e) => {
        e.preventDefault()
        primary()
      }}
    >
      <Stack gap="md">
        <Textarea
          label="What do you want reviewed?"
          description="A pull request link, owner/repo#123, a folder on the server, or a few words about the change."
          placeholder="https://github.com/owner/repo/pull/123"
          autosize
          minRows={2}
          maxRows={6}
          data-autofocus
          data-testid="review-intake-text"
          value={text}
          onChange={(e) => {
            setText(e.currentTarget.value)
            if (resolve.isError) resolve.reset()
          }}
          onKeyDown={(e) => {
            // Enter checks or starts; Shift+Enter is a new line
            if (e.key === 'Enter' && !e.shiftKey && !e.nativeEvent.isComposing) {
              e.preventDefault()
              primary()
            }
          }}
          error={textError}
        />

        <Box mih={132}>
          <Stack gap="sm">
            {resolve.isPending && (
              <Group gap={10} wrap="nowrap" data-testid="review-intake-pending">
                <Loader size={16} />
                <Text size="sm">Reading it…</Text>
                {slow && (
                  <Text size="xs" c="dimmed">
                    Anything that is not a known link goes to a small AI model, which takes a few seconds.
                  </Text>
                )}
              </Group>
            )}
            {resolve.isError && !textError && (
              <Alert color="danger" variant="light" title="Could not read it" data-testid="review-intake-error">
                <ReviewProblemText problem={reviewProblem(resolve.error, 'The review API did not answer.')} />
              </Alert>
            )}
            {read ? (
              <IntakeResult
                result={read.result}
                stale={!fresh}
                title={title}
                onTitle={setTitle}
                onPick={(picked) => {
                  setText(picked)
                  check(picked)
                }}
                onOpenRun={(runId) => {
                  onDone()
                  navigate(`/reviews/${runId}`)
                }}
              />
            ) : (
              !resolve.isPending && !resolve.isError && <AcceptedForms />
            )}
            <ExistingRunOnHead
              error={create.error}
              pending={create.isPending}
              onOpenRun={(runId) => {
                onDone()
                navigate(`/reviews/${runId}`)
              }}
              onStartAnyway={() => create.variables && submit({ ...create.variables, newRun: true })}
            />
          </Stack>
        </Box>

        <Group justify="space-between" gap="xs">
          <Anchor component="button" type="button" size="xs" onClick={() => setMode('fields')} data-testid="review-intake-manual">
            Fill in the fields yourself
          </Anchor>
          <Group gap="xs">
            <DryRunCheckbox checked={dryRun} onChange={setDryRun} />
            <Button size="xs" variant="subtle" color="gray" onClick={onDone}>
              Cancel
            </Button>
            <Button
              size="xs"
              type="submit"
              miw={104}
              disabled={current === ''}
              loading={resolve.isPending || create.isPending}
              data-testid="review-intake-primary"
            >
              {ready ? 'Start review' : 'Check'}
            </Button>
          </Group>
        </Group>
      </Stack>
    </form>
  )
}

/** GitHub #88: run every step against the real change, but send nothing to the code host. */
function DryRunCheckbox({ checked, onChange }: { checked: boolean; onChange: (value: boolean) => void }) {
  return (
    <Tooltip label="Runs every step but posts no review, status or approval; what it would send is kept on the run." withArrow openDelay={300}>
      <Checkbox
        size="xs"
        label="Dry run"
        checked={checked}
        onChange={(e) => onChange(e.currentTarget.checked)}
        data-testid="review-intake-dry-run"
      />
    </Tooltip>
  )
}

/**
 * New review: text first (`POST /api/review-runs/resolve`, then `POST /api/review-runs`), with the
 * fields form one link away.
 */
export function NewReviewModal({ opened, onClose }: { opened: boolean; onClose: () => void }) {
  return (
    <Modal opened={opened} onClose={onClose} title={<Text fw={700}>New review</Text>} size="lg">
      {/* mounted only while open, so each opening starts from a clean form */}
      {opened && <Intake onDone={onClose} />}
    </Modal>
  )
}
