import { Stack, Text, Title } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { BeforeAfter } from './BeforeAfter'
import { useStayAtTop } from './useStayAtTop'

/** Whole screens with every suggestion on at once. For the rest of the app, pick "All suggestions" under the lightning in the toolbar. */
export default { title: 'Suggestions/Everything together' } satisfies Meta

const together = (intro: string, stories: { id: string; name: string; phone?: boolean; height?: number }[]): StoryObj => ({
  render: function Together() {
    useStayAtTop(intro)
    return (
      <Stack gap="md">
        <Title order={2} size="h3">{intro}</Title>
        <Text size="sm">Before is today. After has every suggestion on.</Text>
        {stories.map((s) => <BeforeAfter key={`${s.id} ${s.phone}`} id="all" story={s} />)}
      </Stack>
    )
  },
})
const both = (id: string, name: string, height = 1000) => [{ id, name, height }, { id, name: `${name}, on a phone`, phone: true, height: 900 }]

export const Transcript: StoryObj = { name: 'A transcript', ...together('A transcript', both('review-transcript-page--finished', 'What a reviewer did')) }
