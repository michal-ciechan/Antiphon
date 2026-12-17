import type { Meta, StoryObj } from '@storybook/react'
import { Badge, Box, Group, Paper, Stack, Text } from '@mantine/core'
import { ReviewDownloadMenu } from './ReviewDownloadMenu'

/**
 * The download picker of a review run (2026-12-17): on a workflow step's window, each execution, each workflow section, the
 * iteration toolbar, the timeline, the transcript page and the run header. It picks what goes in the zip: inputs, outputs,
 * transcripts, the OTLP trace, and the decisions and logic. The real placements are in Review/Review run (Workflow live,
 * Timeline). In Storybook the zip link points at the real API, so it does not download here.
 */
const meta: Meta<typeof ReviewDownloadMenu> = {
  title: 'Review/Downloads',
  component: ReviewDownloadMenu,
  parameters: { layout: 'padded' },
  beforeEach: () => localStorage.removeItem('antiphon.review.download.include'),
}
export default meta

type Story = StoryObj<typeof ReviewDownloadMenu>

const RUN = '7f9c2a10-0000-4000-8000-000000000618'

/** One agent of a fan-out step (reviewer · security, iteration 3), the picker open. */
export const AgentPickerOpen: Story = {
  render: () => (
    <Box h={420}>
      <Group justify="flex-end" w={360}>
        <ReviewDownloadMenu runId={RUN} target={{ nodes: ['reviewer'], item: 'security' }} label="reviewer · security (3 executions)" defaultOpened />
      </Group>
    </Box>
  ),
}

/** The run header's whole-run button. */
export const WholeRunButton: Story = {
  render: () => <ReviewDownloadMenu runId={RUN} target={{}} label="the whole run" variant="button" buttonText="Download artifacts" />,
}

/** The workflow toolbar's iteration button, open. */
export const IterationButtonOpen: Story = {
  render: () => (
    <Box h={420}>
      <Group justify="flex-end" w={420}>
        <ReviewDownloadMenu runId={RUN} target={{ iteration: 3 }} label="iteration 3" variant="button" buttonSize="compact-xs"
          buttonText="Download it3" defaultOpened />
      </Group>
    </Box>
  ),
}

/** Each execution of a step's window gets its own icon, beside its raw parts. */
export const ExecutionRows: Story = {
  render: () => (
    <Paper withBorder p="sm" w={360}>
      <Stack gap={6}>
        {['it1 · security', 'it2 · security', 'it3 · security', 'it3 · style'].map((label, index) => (
          <Group key={label} gap={4} wrap="nowrap">
            <Text size="xs" fw={600}>{label}</Text>
            <ReviewDownloadMenu runId={RUN} target={{ executions: [`execution-${index}`] }} label={`reviewer ${label}`} />
          </Group>
        ))}
      </Stack>
    </Paper>
  ),
}

/** A collapsed workflow section: the icon downloads every execution of its steps. */
export const SectionGroup: Story = {
  render: () => (
    <Paper p="xs" w={340} style={{ borderLeft: '4px solid #40c057' }}>
      <Group justify="space-between" wrap="nowrap" gap={8}>
        <Group gap={6} wrap="nowrap">
          <Text size="12px" fw={700}>Review</Text>
          <Text size="10px" c="dimmed">5 steps · collapsed</Text>
        </Group>
        <Group gap={4} wrap="nowrap">
          <Badge size="xs" color="green" variant="light">5/5 done</Badge>
          <ReviewDownloadMenu runId={RUN} target={{ nodes: ['review', 'reviewer', 'collate', 'verify', 'publish'] }} label="section Review (5 steps)" />
        </Group>
      </Group>
    </Paper>
  ),
}
