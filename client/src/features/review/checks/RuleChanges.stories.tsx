import { Box, Paper, Text } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { useState } from 'react'
import { useSuggestion } from '../../../shared/suggestions'
import { NOW, httpApi, storyFrame } from '../run/runStorySeed'
import type { RuleChange } from './ruleChange'
import { RuleChanges } from './RuleChanges'
import { DISMISSED_WEEKS, RULE_CHANGES } from './ruleChangeSeed'

/** Changes to the checks that lost disputes suggest. The app has no such page yet. */
const meta: Meta = { title: 'Review/Suggested rule changes', parameters: { layout: 'fullscreen' }, beforeEach: () => httpApi() }
export default meta

type Story = StoryObj

function Page({ start }: { start: RuleChange[] }) {
  const [items, setItems] = useState(start)
  const on = useSuggestion('rule-changes')
  if (!on)
    return (
      <Paper withBorder p="lg" m="md">
        <Text size="sm" fw={600}>Today there is no page for this.</Text>
        <Text size="xs" c="dimmed">
          Antiphon already writes these suggestions and opens pull requests for them, but they can only be read through the API.
        </Text>
      </Paper>
    )
  return (
    <Box p="md">
      <RuleChanges items={items} weeks={items.length ? DISMISSED_WEEKS : []} now={NOW} onAct={(c, action, text) =>
        setItems((all) => all.map((x) => x.id !== c.id ? x
          : action === 'edit' ? { ...x, patchText: text ?? x.patchText }
            : action === 'dismiss' ? { ...x, status: 'rejected' }
              : { ...x, problem: null, pullRequestNumber: x.pullRequestNumber ?? 641,
                pullRequestUrl: x.pullRequestUrl ?? 'https://github.com/lumen/payments-api/pull/641',
                ...(action === 'approve' ? { status: 'merged', mergedAt: new Date(NOW).toISOString(), mergedBy: 'Hugo Martin' }
                  : { status: 'awaiting-eval' }) }))} />
    </Box>
  )
}

const page = (start: RuleChange[]) => storyFrame(<Page start={start} />)

/** Two need a person, two move by themselves. */
export const Waiting: Story = { render: () => page(RULE_CHANGES) }

/** What was merged in the last months, and whether people dismiss those checks less since. */
export const Merged: Story = { ...Waiting, play: async ({ canvas, userEvent }) => {
  const tab = canvas.queryByText(/^Merged \d/)
  if (tab) await userEvent.click(tab)
} }

export const MergedOnPhone: Story = { ...Merged, globals: { viewport: { value: 'iphone12' } } }

/** Nothing has been suggested. */
export const Empty: Story = { render: () => page([]) }

export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: () => page(RULE_CHANGES) }
