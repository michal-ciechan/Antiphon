import type { ExecutionArtifactsDto, NodeExecutionDto, ReviewRunDetailDto } from '../../api/reviewEngine'
import type { StubCall } from '../../stories/support/stubApi'
import { otlpDocument, type FixtureAttr, type FixtureSpan } from '../trace-viewer/traceFixtures'

/**
 * A reviewer's transcript on payments-api#612 as a person reads it: a first attempt that lost its seat, then the attempt that found
 * the over-refund race, with thinking, reads, a failed test run, a sub-agent and a long tool answer.
 */

const SERVICE_FILE = [
  'public async Task<RefundResult> RefundAsync(RefundRequest request, CancellationToken ct)',
  '{',
  '    var refund = await _db.Refunds.SingleAsync(r => r.PaymentId == request.PaymentId, ct);',
  '    var remaining = refund.Payment.Amount - refund.Payment.RefundedAmount;',
  '    if (request.PartialAmount > remaining) throw new OverRefundException(remaining);',
  '    using (await _lock.AcquireAsync(refund.PaymentId))',
  '    {',
  '        refund.Apply(request);',
  '    }',
  '    await _db.SaveChangesAsync(ct);',
  '    return RefundResult.From(refund);',
  '}',
]

const LONG_FILE = Array.from({ length: 14 },
  (_, i) => SERVICE_FILE.map((line, j) => `${String(i * SERVICE_FILE.length + j + 60).padStart(4)}  ${line}`))
  .flat()
  .join('\n')

const TEST_OUTPUT = [
  'Running tests from tests/Refunds.Tests/bin/Debug/net10.0/Refunds.Tests.dll',
  '  passed RefundServiceTests.Full_refund_settles_the_payment (212 ms)',
  '  passed RefundServiceTests.Partial_refund_leaves_the_remainder (188 ms)',
  '  failed RefundServiceTests.Two_partial_refunds_at_once_never_exceed_the_payment (1.4 s)',
  '    Expected RefundedAmount to be less than or equal to 100.00, but found 160.00.',
  '      at Refunds.Tests.RefundServiceTests.Two_partial_refunds_at_once_never_exceed_the_payment() line 141',
  'Test run summary: Failed! total: 3, failed: 1, succeeded: 2',
].join('\n')

const ANSWER = JSON.stringify(
  {
    findings: [
      {
        checkId: 'CHK-0142',
        severity: 'major',
        confidence: 0.81,
        file: 'src/Refunds/RefundService.cs',
        line: 88,
        title: 'Over-refund race: the save runs after the payment lock is released',
      },
    ],
    checks: { 'CHK-0142': 'finding', 'CHK-0087': 'pass', 'CHK-0402': 'pass' },
  },
  null,
  2,
)

const CLEAN = JSON.stringify({ findings: [], checks: { 'CHK-0311': 'pass', 'CHK-0033': 'pass' } }, null, 2)

const agent = { 'gen_ai.operation.name': 'invoke_agent', 'openinference.span.kind': 'AGENT' }

/** `content` is what "Show content" adds; a `running` reviewer stops at its sub-agent. */
export function reviewerTranscript(
  content: boolean, state: 'done' | 'failed' | 'running' = 'done', group = 'concurrency',
): FixtureSpan[] {
  const text = (values: Record<string, FixtureAttr>) => (content ? values : {})
  const answer = group === 'security' ? CLEAN : ANSWER
  const chat = (id: string, start: number, end: number, tokens: [number, number], attrs: Record<string, FixtureAttr> = {},
    events: FixtureSpan['events'] = []): FixtureSpan => ({
    id, parent: 'attempt-2', name: 'chat opus', start, end, kind: 3, events,
    attrs: {
      'gen_ai.operation.name': 'chat',
      'openinference.span.kind': 'LLM',
      'gen_ai.request.model': 'opus',
      'gen_ai.usage.input_tokens': tokens[0],
      'gen_ai.usage.output_tokens': tokens[1],
      ...attrs,
    },
  })
  const tool = (id: string, name: string, start: number, end: number, input: Record<string, unknown>, output: string, failed = false,
    parent = 'attempt-2'): FixtureSpan => ({
    id, parent, name: `execute_tool ${name}`, start, end, error: failed,
    attrs: {
      'gen_ai.operation.name': 'execute_tool',
      'openinference.span.kind': 'TOOL',
      'gen_ai.tool.name': name,
      ...(failed ? { 'error.type': 'tool_error', 'antiphon.tool.is_error': true } : {}),
      ...text({ 'input.value': JSON.stringify(input), 'output.value': output }),
    },
  })
  const end = state === 'running' ? 96_000 : 148_000
  const attempts: FixtureSpan[] = [
    {
      id: 'execution', name: `invoke_agent ${group}`, start: 0, end, error: state === 'failed',
      attrs: { ...agent, 'antiphon.cost_usd': 1.18, ...(state === 'running' ? { 'antiphon.in_progress': true } : {}) },
    },
    {
      id: 'attempt-1', parent: 'execution', name: 'invoke_agent claude-cli', start: 200, end: 21_000, error: true,
      attrs: {
        ...agent,
        'gen_ai.request.model': 'opus',
        'antiphon.attempt': 1,
        'antiphon.exit_code': 137,
        'antiphon.call.status': 'failed',
        'antiphon.call.outcome': 'failed',
        'antiphon.error.reason': 'runner seat lost: the runner restarted',
        'antiphon.usage.input_tokens': 18_400,
        'antiphon.usage.output_tokens': 210,
        ...text({ 'antiphon.stderr': 'connection to runner server2 closed (exit 137)' }),
      },
    },
    {
      id: 'attempt-2', parent: 'execution', name: 'invoke_agent claude-cli', start: 24_000, end, error: state === 'failed',
      attrs: {
        ...agent,
        'gen_ai.request.model': 'opus',
        'antiphon.attempt': 2,
        'antiphon.usage.input_tokens': 212_600,
        'antiphon.usage.output_tokens': 4_930,
        ...(state === 'running'
          ? { 'antiphon.in_progress': true }
          : state === 'failed'
            ? {
                'antiphon.exit_code': 1, 'antiphon.call.status': 'failed', 'antiphon.call.outcome': 'failed',
                'antiphon.error.reason': 'the answer was not valid review-findings/1 JSON',
              }
            : { 'antiphon.exit_code': 0, 'antiphon.call.status': 'completed' }),
        ...text({
          'input.value': `Review lumen/payments-api#612 as the ${group} reviewer. ` +
            'Read the context pack first, then answer with review-findings/1.',
          ...(state === 'done' ? { 'output.value': answer, 'output.mime_type': 'application/json' } : {}),
        }),
      },
    },
  ]
  const steps: FixtureSpan[] = [
    chat('plan', 24_200, 33_000, [21_400, 640], {
      'antiphon.thinking.chars': 318,
      ...text({
        'output.value': "I'll start with the refund service, since the lock was added in this change.",
        'antiphon.thinking.text':
          'The diff wraps refund.Apply in a lock, but SaveChangesAsync is outside the using block. If the lock only covers the in-memory ' +
          'change, two requests can both read the old RefundedAmount. I need to see whether the entity has a concurrency ' +
          'token that would ' +
          'make the second save fail before I call this a race.',
      }),
    }, [{ name: 'antiphon.user_prompt', at: 24_200, attrs: { 'antiphon.prompt.chars': 128 } }]),
    tool('read-service', 'Read', 33_100, 33_600, { file_path: 'src/Refunds/RefundService.cs' }, LONG_FILE),
    tool('grep-token', 'Grep', 33_700, 34_900, { pattern: 'IsConcurrencyToken|IsRowVersion', path: 'src' },
      'src/Orders/OrderConfiguration.cs:31'),
    tool('read-missing', 'Read', 35_000, 35_100, { file_path: 'src/Refunds/RefundConfiguration.g.cs' }, 'File does not exist.', true),
    chat('no-token', 35_300, 47_000, [38_900, 910], {
      'antiphon.thinking.chars': 121,
      ...text({
        'output.value': 'Only `Order` has a row version. `Refund` has none, so nothing stops the second save. ' +
          'I will reproduce it with the tests.',
        'antiphon.thinking.text': 'No concurrency token on Refund or Payment. The race is real unless the isolation level is serializable.',
      }),
    }),
    tool('run-tests', 'Bash', 47_200, 71_000, { command: 'dotnet run --project tests/Refunds.Tests' }, TEST_OUTPUT, true),
    {
      id: 'explore', parent: 'attempt-2', name: 'invoke_agent Explore', start: 71_300, end: 95_000,
      attrs: { ...agent, 'gen_ai.agent.name': 'Explore',
        ...text({ 'input.value': 'Find every caller that can refund one payment twice at the same time.' }) },
    },
    tool('explore-grep', 'Grep', 72_000, 73_400, { pattern: 'RefundAsync\\(', path: 'src' },
      'src/Api/RefundsController.cs:44\nsrc/Jobs/AutoRefundJob.cs:71', false, 'explore'),
    tool('explore-read', 'Read', 74_000, 74_600, { file_path: 'src/Jobs/AutoRefundJob.cs' }, SERVICE_FILE.join('\n'), false, 'explore'),
  ]
  if (state === 'running') return [...attempts, ...steps]
  const last = chat('answer', 95_400, 147_500, [152_300, 3_380], {
    ...(state === 'failed' ? { 'antiphon.content.truncated': true } : {}),
    ...text({ 'output.value': state === 'failed' ? `${ANSWER.slice(0, 180)}\n…[antiphon: 9412 characters truncated]…` : answer }),
  }, [
    { name: 'antiphon.compaction', at: 96_000,
      attrs: { 'antiphon.compaction.trigger': 'auto', 'antiphon.compaction.tokens_before': 152_300 } },
    { name: 'antiphon.turn_end', at: 147_500, attrs: { 'antiphon.stop_reason': state === 'failed' ? 'max_tokens' : 'end_turn' } },
  ])
  return [...attempts, ...steps, last]
}

/** The reviewer execution of `run` the transcript belongs to. */
export function reviewerExecution(run: ReviewRunDetailDto): NodeExecutionDto {
  const reviewers = run.nodes.filter((n) => n.kind === 'Agent' && !!n.itemKey).reverse()
  const execution = reviewers.find((n) => n.itemKey === 'concurrency') ?? reviewers[0]
  if (!execution) throw new Error(`Run ${run.id} has no reviewer execution`)
  return execution
}

export function transcriptRoutes(run: ReviewRunDetailDto, state: 'done' | 'failed' | 'running') {
  const execution = reviewerExecution(run)
  const artifacts: ExecutionArtifactsDto = {
    executionId: execution.id,
    kind: 'Agent',
    items: [1, 2].flatMap((attempt) => (['input', 'output', 'transcript'] as const).map((part) => ({
      part, attempt, taskId: null, available: part !== 'output' || attempt === 2, reason: part !== 'output' || attempt === 2 ? null : 'the attempt gave no answer',
    }))),
  }
  const status = state === 'done' ? 'Succeeded' : state === 'failed' ? 'Failed' : 'Running'
  const withState: ReviewRunDetailDto = { ...run, nodes: run.nodes.map((n) => (n.id === execution.id ? { ...n, status } : n)) }
  return {
    'GET /api/review-runs/:id': withState,
    'GET /api/review-runs/:id/executions/:executionId/artifacts': artifacts,
    'GET /api/review-runs/:id/executions/:executionId/artifacts/output': { text: `${ANSWER}\n(the whole answer, as the server kept it)`, nextOffset: null },
    'GET /api/review-runs/:id/executions/:executionId/trace': ({ url }: StubCall) => {
      const attempt = url.searchParams.get('attempt')
      const asked = run.nodes.find((n) => url.pathname.includes(n.id)) ?? execution
      const spans = reviewerTranscript(url.searchParams.get('content') === 'true', asked.id === execution.id ? state : 'done', asked.itemKey ?? undefined)
      if (!attempt) return otlpDocument(spans)
      const other = `attempt-${attempt === '1' ? 2 : 1}`
      const kept = new Set(spans.filter((s) => s.id === other).map((s) => s.id))
      const parentsGone = (s: FixtureSpan) =>
        kept.has(s.id) || (!!s.parent && (kept.has(s.parent) || (s.parent === 'explore' && other === 'attempt-2')))
      return otlpDocument(spans.filter((s) => !parentsGone(s)))
    },
  }
}
