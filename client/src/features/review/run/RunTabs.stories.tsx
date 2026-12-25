import { Box, Stack, Text } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import { NEVER, status, type StubCall, type StubRoutes } from '../../../stories/support/stubApi'
import { ConfigTab } from './ConfigTab'
import { DiffCoveragePanel } from './DiffCoveragePanel'
import { FinalPromptsPanel } from './FinalPrompts'
import { LookupsTab } from './LookupsTab'
import { RiskTierPanel } from './RiskTierPanel'
import { httpApi, storyFrame } from './runStorySeed'
import { CONFIG, DEFAULT_TIER, FULL_COVERAGE, LOOKUPS, PARTIAL_COVERAGE, PROMPTS, RISK_TIER, RUN, RUN_POLICY,
  promptChange } from './runTabsStorySeed'
import { SummaryLayoutTab } from './SummaryLayoutTab'

/** The run page's quieter tabs: what the reviewers looked up, the comment Antiphon posts, and the settings and prompts it used. */
const meta: Meta = {
  title: 'Review/Run tabs',
}
export default meta

type Story = StoryObj

const serve = (routes: StubRoutes) => () => httpApi(routes)
const LOOKUPS_ROUTE = 'GET /api/review-runs/:id/context-reads'

/** What each reviewer opened beyond the files it was given, and who repeated whom. */
export const Lookups: Story = {
  beforeEach: serve({ [LOOKUPS_ROUTE]: LOOKUPS }),
  render: () => storyFrame(<LookupsTab runId={RUN.id} coverage={FULL_COVERAGE} />),
}

/** No reviewer looked anything up. */
export const LookupsEmpty: Story = {
  beforeEach: serve({
    [LOOKUPS_ROUTE]: {
      runId: RUN.id,
      summary: { lookups: 0, reads: 0, heldReads: 0, changedReads: 0, unchangedReads: 0, greps: 0, globs: 0, repeated: 0 },
      iterations: [],
    },
  }),
  render: () => storyFrame(<LookupsTab runId={RUN.id} />),
}

/** The lookups could not be read. */
export const LookupsError: Story = {
  beforeEach: serve({ [LOOKUPS_ROUTE]: status(500, { title: 'The lookups could not be read' }) }),
  render: () => storyFrame(<LookupsTab runId={RUN.id} />),
}

/** A change too large to read whole: nine production files no reviewer saw. */
export const DiffCoveragePartial: Story = {
  beforeEach: serve({}),
  render: () => storyFrame(<DiffCoveragePanel coverage={PARTIAL_COVERAGE} />),
}

const PREVIEW = 'POST /api/review-runs/:id/template-preview'
const RENDERED: Record<string, string> = {
  publish: [
    '<details open><summary><b>3 things to fix before this merges</b> · round 3 of 3</summary>\n',
    '| | Finding | Where |', '|---|---|---|',
    '| **Blocker** | Idempotency key is not scoped to the merchant | `IdempotencyStore.cs:41` |',
    '| Major | Over-refund race: the save runs after the payment lock is released | `RefundService.cs:88` |',
    '| Major | Migration rewrites `amount` in place | `20261118_partial_refunds.sql:12` |',
    '\n</details>\n',
  ].join('\n'),
  approval: '**Approved by Antiphon** at `3b81f0d`: no open findings, 4 required checks passed.\n',
  gate: '**Hugo Martin asked for another round**\n\n> Check the refund ledger against the double-entry invariant.\n',
}

/** The review comment as it will read on the pull request, with the layout that shapes it. */
export const SummaryComment: Story = {
  beforeEach: serve({ [PREVIEW]: ({ body }: StubCall) => ({ rendered: RENDERED[(body as { comment: string }).comment] }) }),
  render: () => storyFrame(<SummaryLayoutTab runId={RUN.id} />, { path: `/reviews/${RUN.id}?tab=summary` }),
}

/** A layout the server refuses. */
export const SummaryRefused: Story = {
  beforeEach: serve({
    [PREVIEW]: status(422, { title: 'Unprocessable Entity', detail: 'Sections must name findings: a layout cannot drop it.' }),
  }),
  render: () => storyFrame(<SummaryLayoutTab runId={RUN.id} />, { path: `/reviews/${RUN.id}?tab=summary` }),
}

const configRoutes: StubRoutes = {
  'GET /api/review-runs/:id/config': CONFIG,
  'GET /api/review-runs/:id/policy': RUN_POLICY,
  'GET /api/review-runs/:id/prompts': PROMPTS,
}
const config = (initialSection?: Parameters<typeof ConfigTab>[0]['initialSection']) =>
  storyFrame(<ConfigTab run={RUN} initialSection={initialSection} />, { path: `/reviews/${RUN.id}?tab=config` })

/** Which layers of settings the run used, from the built-in defaults to the repository. */
export const ConfigOverview: Story = { beforeEach: serve(configRoutes), render: () => config() }

/** Every check, and which layer added, changed or turned it off. */
export const ConfigChecks: Story = { beforeEach: serve(configRoutes), render: () => config('checks') }

/** The policy values in force: what blocks, who must approve, and which layer said so. */
export const ConfigPolicy: Story = { beforeEach: serve(configRoutes), render: () => config('policy') }

/** The steps that ran, with the one the team inserted. */
export const ConfigWorkflow: Story = { beforeEach: serve(configRoutes), render: () => config('workflow') }

/** Which model each check goes to. */
export const ConfigModels: Story = { beforeEach: serve(configRoutes), render: () => config('models') }

/** What the organisation locked, and the change it refused. */
export const ConfigGuards: Story = { beforeEach: serve(configRoutes), render: () => config('guards') }

/** The settings could not be read. */
export const ConfigError: Story = {
  beforeEach: serve({ 'GET /api/review-runs/:id/config': status(500, { title: 'The team bundle could not be fetched' }) }),
  render: () => config(),
}

/** Still loading. */
export const ConfigLoading: Story = { beforeEach: serve({ 'GET /api/review-runs/:id/config': NEVER }), render: () => config() }

/** The exact prompt a reviewer got, coloured by who wrote each part. */
export const FinalPrompts: Story = {
  beforeEach: serve(configRoutes),
  render: () => storyFrame(<FinalPromptsPanel run={RUN} />),
}

const propose: Story['play'] = async ({ canvasElement }) => {
  const canvas = within(canvasElement)
  await userEvent.click(await canvas.findByText('Do not flag style.'))
  const box = await canvas.findByTestId('request-change')
  await userEvent.type(within(box).getByLabelText('The change, in words'), 'stop flagging missing changelog entries on refunds PRs')
  await userEvent.click(within(box).getByRole('button', { name: 'Propose the change' }))
}

/** A prompt change asked for in plain words, with the proposed edit before its pull request is opened. */
export const FinalPromptsChange: Story = {
  beforeEach: serve({ ...configRoutes, 'POST /api/review-prompt-changes': promptChange() }),
  render: () => storyFrame(<FinalPromptsPanel run={RUN} />),
  play: propose,
}

/** The same request refused, because the organisation locks that part. */
export const FinalPromptsRefused: Story = {
  beforeEach: serve({
    ...configRoutes,
    'POST /api/review-prompt-changes': promptChange({
      status: 'refused', patchText: null, promptDiff: null, guard: 'lockPrompts reviewer-brief#do-not-flag',
      problem: 'org lumen/engineering locks this part of the brief. Ask in the engineering repository instead.',
    }),
  }),
  render: () => storyFrame(<FinalPromptsPanel run={RUN} />),
  play: propose,
}

/** No prompt was stored for this run. */
export const FinalPromptsEmpty: Story = {
  beforeEach: serve({ 'GET /api/review-runs/:id/prompts': { ...PROMPTS, prompts: [], changeRequests: [] } }),
  render: () => storyFrame(<FinalPromptsPanel run={RUN} />),
}

/** Why this change counts as high risk, the default tier, and the one-line form. */
export const RiskTiers: Story = {
  beforeEach: serve({}),
  render: () =>
    storyFrame(
      <Stack maw={860} gap="lg">
        {[
          { label: 'A tier set by the files it touches', node: <RiskTierPanel tier={RISK_TIER} /> },
          { label: 'No rule matched: the default', node: <RiskTierPanel tier={DEFAULT_TIER} /> },
          { label: 'In the config overview', node: <RiskTierPanel tier={RISK_TIER} compact /> },
        ].map(({ label, node }) => (
          <Box key={label}>
            <Text size="xs" c="dimmed" mb={4}>{label}</Text>
            {node}
          </Box>
        ))}
      </Stack>,
    ),
}

/** The policy in force, on a phone. */
export const ConfigPolicyOnPhone: Story = { ...ConfigPolicy, globals: { viewport: { value: 'iphone12' } } }
