import type { AuditRecordDto } from '../../api/audit'
import type { AffectedStageDto } from '../../api/cascade'
import type { BranchDiffDto } from '../../api/projects'
import type { StageDto } from '../../api/workflows'
import type { ArtifactVersion } from '../artifact'
import type { TimelineMessage } from './types'

/** Story data for a workflow's parts: "Payout retries", from its spec to the code, waiting at the plan's gate. */

export const WORKFLOW_ID = 'workflow-payout-retries'

const stage = (n: number, name: string, status: StageDto['status'], gateRequired = false, currentVersion = 1): StageDto => ({
  id: `stage-${n + 1}`, name, stageOrder: n, status, gateRequired, currentVersion,
})
export const STAGES: StageDto[] = [stage(0, 'Spec', 'Completed', true, 2), stage(1, 'Plan', 'Running', true, 3),
  stage(2, 'Code', 'Pending'), stage(3, 'Review', 'Pending', true)]
export const FAILED_STAGES: StageDto[] = [stage(0, 'Spec', 'Completed'), stage(1, 'Plan', 'Completed', true), stage(2, 'Code', 'Failed'),
  stage(3, 'Review', 'Pending', true)]
export const LONG_STAGES: StageDto[] = ['Discovery', 'Requirements', 'Architecture', 'Security review', 'Implementation plan', 'Code',
  'Integration tests', 'Release notes'].map(
  (name, i) => stage(i, name, i < 4 ? 'Completed' : i === 4 ? 'Running' : 'Pending', i % 2 === 0, i === 2 ? 4 : 1),
)

export const PLAN_V2 = `# Payout retries

A payout that fails at the bank is tried again without a person.

## What changes

- Retry after 1, 5 and 25 minutes.
- Stop after 3 tries and tell support.

## Risks

Paying twice if the bank accepted the first try but did not answer.
`
export const PLAN_V3 = `# Payout retries

A payout that fails at the bank is tried again without a person.

## What changes

- Retry after 1, 5 and 25 minutes, plus up to 20% random delay.
- Send the same idempotency key on every try.
- Stop after 3 tries and tell support.

| Try | Waits | Then |
| --- | --- | --- |
| 1 | 1 min | try again |
| 2 | 5 min | try again |
| 3 | 25 min | a person decides |

\`\`\`csharp
await bank.SendAsync(payout, idempotencyKey: payout.Id);
\`\`\`

## Risks

The bank keeps a key for 24 hours, so a retry by hand after that could pay twice.
`

export const VERSIONS: ArtifactVersion[] = [
  { version: 3, createdAt: '2026-12-21T13:40:00Z', isCurrent: true }, { version: 2, createdAt: '2026-12-21T11:05:00Z', isCurrent: false },
  { version: 1, createdAt: '2026-12-20T16:30:00Z', isCurrent: false },
]

const said = (id: string, type: TimelineMessage['type'], minute: string, content: string,
  extra: Partial<TimelineMessage> = {}): TimelineMessage => ({
  id, type, content, timestamp: `2026-12-21T13:${minute}:00Z`, stageId: 'stage-2', stageName: 'Plan', ...extra,
})
const spec = { stageId: 'stage-1', stageName: 'Spec' }
export const MESSAGES: TimelineMessage[] = [
  said('m1', 'user-prompt', '02', 'Failed payouts should be retried without support having to click.', { ...spec, author: 'druiz' }),
  said('m2', 'agent', '04', 'I wrote the spec: three retries, then a person decides.', { ...spec, model: 'opus' }),
  said('m3', 'system-event', '20', 'Spec approved by Dana Ruiz', { ...spec, eventType: 'gate-approved' }),
  said('m4', 'tool-call', '22', 'Read BankClient.cs', { toolName: 'read_file', toolInput: 'src/Payouts/BankClient.cs',
    toolOutput: 'public Task SendAsync(Payout payout, string idempotencyKey)' }),
  said('m5', 'agent', '26',
    'The bank client already takes an **idempotency key**, so a retry with the same key cannot pay twice:\n\n'
      + '- the key is the payout id\n- the bank keeps it for 24 hours', { model: 'opus' }),
  said('m6', 'user-comment', '31', 'Add a random delay, or every payout of an outage retries in the same second.', { author: 'hmartin' }),
  said('m7', 'agent', '39', 'Added up to 20% random delay. Version 3 of the plan is ready for you.', { model: 'opus' }),
]

export const AFFECTED: AffectedStageDto[] = [
  { stageId: 'stage-2', stageName: 'Plan', stageOrder: 1, currentVersion: 3, reason: 'It was written from version 2 of the spec.',
    defaultAction: 'UpdateFromDiff' },
  { stageId: 'stage-3', stageName: 'Code', stageOrder: 2, currentVersion: 1, reason: 'It implements the plan above.',
    defaultAction: 'Regenerate' },
  { stageId: 'stage-4', stageName: 'Release notes', stageOrder: 3, currentVersion: 1, reason: 'It names the feature only.',
    defaultAction: 'KeepAsIs' },
]

export const BRANCH_DIFF: BranchDiffDto = {
  baseBranch: 'main', headBranch: 'antiphon/payout-retries', prNumber: 618, prUrl: 'https://github.com/lumen/payments-api/pull/618',
  prTitle: 'Retry failed payouts', prState: 'open',
  files: [
    { filename: 'docs/plans/payout-retries.md', additions: 4, deletions: 1,
      patch: '@@ -5,4 +5,7 @@\n ## What changes\n \n-- Retry after 1, 5 and 25 minutes.\n'
        + '+- Retry after 1, 5 and 25 minutes, plus up to 20% random delay.\n'
        + '+- Send the same idempotency key on every try.\n - Stop after 3 tries and tell support.' },
    { filename: 'src/Payouts/PayoutRetryJob.cs', additions: 5, deletions: 2,
      patch: '@@ -18,6 +18,9 @@ public sealed class PayoutRetryJob\n     {\n-        await bank.SendAsync(payout);\n'
        + '-        payout.Tries++;\n+        payout.Tries++;\n+        await store.SaveAsync(payout);\n'
        + '+        await bank.SendAsync(payout, idempotencyKey: payout.Id);\n+        if (payout.Tries >= 3)\n'
        + '+            await support.TellAsync(payout);\n     }' },
    { filename: 'src/Payouts/Backoff.cs', additions: 3, deletions: 0,
      patch: '@@ -0,0 +1,3 @@\n+namespace Payouts;\n+\n'
        + '+public static class Backoff { public static readonly int[] Minutes = [1, 5, 25]; }' },
    { filename: 'tests/Payouts.Tests/PayoutRetryJobTests.cs', additions: 2, deletions: 0,
      patch: '@@ -40,3 +40,5 @@\n     }\n+    [Test]\n+    public Task Stops_after_three_tries() => Run(tries: 3);\n }' },
  ],
}

const record = (id: string, eventType: string, summary: string, full: object | null,
  extra: Partial<AuditRecordDto> = {}): AuditRecordDto => ({
  id, workflowId: WORKFLOW_ID, stageId: 'stage-2', stageExecutionId: 'exec-1', eventType, modelName: null, tokensIn: 0, tokensOut: 0,
  costUsd: 0, durationMs: 0, clientIp: null,
  gitTagName: null, userId: null, summary, fullContent: full && JSON.stringify(full), createdAt: '2026-12-21T13:26:00Z', ...extra,
})
export const LLM_RECORD = record('r1', 'LlmCall', 'Plan: draft version 3', {
  model: 'opus', stage: 'Plan', tokensIn: 18_204, tokensOut: 1_312,
  prompt: [
    { role: 'system', content: 'You write plans that an engineer can carry out without asking.' },
    { role: 'user', content: 'Add a random delay, or every payout of an outage retries in the same second.' },
  ],
  output: 'Retry after 1, 5 and 25 minutes, plus up to 20% random delay.',
}, { modelName: 'opus', tokensIn: 18_204, tokensOut: 1_312, costUsd: 0.1238, durationMs: 21_400 })
export const TOOL_RECORD = record('r2', 'ToolInvocation', 'read_file src/Payouts/BankClient.cs', {
  tool: 'read_file', input: 'src/Payouts/BankClient.cs', output: 'public Task SendAsync(Payout payout, string idempotencyKey)',
}, { durationMs: 12 })
