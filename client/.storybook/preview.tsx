import type { Preview } from '@storybook/react'
import { MantineProvider } from '@mantine/core'
import { Notifications } from '@mantine/notifications'
import { INITIAL_VIEWPORTS } from 'storybook/viewport'
import '@mantine/core/styles.css'
import '@mantine/notifications/styles.css'
import { SuggestionContext, parseSuggestions } from '../src/shared/suggestions'
import { theme } from '../src/theme'

const preview: Preview = {
  // `parameters: { now: <ms> }` holds the clock still for one story, then gives it back.
  beforeEach: ({ parameters }) => {
    const now = parameters.now as number | undefined
    if (now === undefined) return
    const realNow = Date.now
    Date.now = () => now
    return () => {
      Date.now = realNow
    }
  },
  // Which waiting UI changes (src/stories/suggestions) a story shows. `off` is the app as it is today.
  initialGlobals: { suggest: 'off', bare: 'off' },
  globalTypes: {
    suggest: {
      description: 'Show the app with the suggested changes',
      toolbar: { icon: 'lightning', dynamicTitle: true, items: [{ value: 'off', title: 'Today' }, { value: 'all', title: 'All suggestions' }] },
    },
  },
  parameters: {
    // Device presets in the viewport toolbar (pick one to see its dimensions / test mobile layouts).
    viewport: { options: INITIAL_VIEWPORTS },
    // The sidebar's order: what to read first, then the app, then old design proposals.
    options: { storySort: { order: ['Suggestions', ['Start here', 'Everything together', 'Bugs', 'Review page', 'Findings and decisions', 'Review list', 'Needs you', 'Cockpit', 'Menu', 'Transcripts', 'Ask people'], 'Grill me', ['Start here', 'All options'], 'Pages', 'Review', 'Agents', '*', 'Scenarios', 'Proposals'] } },
  },
  decorators: [
    // `parameters: { colorScheme: 'light' }` shows one story in the light theme.
    (Story, { globals, parameters }) => (
      <MantineProvider theme={theme} defaultColorScheme="dark" forceColorScheme={parameters.colorScheme === 'light' ? 'light' : undefined}>
        <Notifications position="top-right" />
        {/* Before-and-after frames set `bare`: Storybook's own margins would take a quarter of a phone's width. */}
        {globals.bare === 'on' && <style>{'body.sb-main-padded { padding: 0 !important; }'}</style>}
        <div style={{ padding: globals.bare === 'on' ? 0 : '2rem', background: '#141517', minHeight: '100vh' }}>
          <SuggestionContext.Provider value={parseSuggestions(globals.suggest)}>
            <Story />
          </SuggestionContext.Provider>
        </div>
      </MantineProvider>
    ),
  ],
}

export default preview
