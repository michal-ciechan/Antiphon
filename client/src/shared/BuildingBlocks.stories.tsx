import { Group, Paper, SimpleGrid, Stack, Table, Text } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import type { ReactNode } from 'react'
import { MemoryRouter } from 'react-router'
import { userEvent, within } from 'storybook/test'
import {
  GATEWAY_RELOAD_WINDOW_MS, HEADER_IDENTITY_GATEWAY, recoverExpiredGatewaySession, rememberGatewayMode, resetGatewaySessionForTests,
} from '../api/gatewaySession'
import { stubApi } from '../stories/support/stubApi'
import { PEOPLE_ROUTES, storyClient } from './chromeSeed'
import { ErrorBoundary } from './ErrorBoundary'
import { GatewaySessionBanner } from './GatewaySessionBanner'
import { UserAvatar } from './people/UserAvatar'
import { PipelineIndicator } from './PipelineIndicator'
import { PrRef, type PrRefDetails } from './PrRef'
import { CardSkeleton, InlineSkeleton, PageSkeleton, PanelSkeleton } from './SkeletonLayouts'

/** The small shared pieces every page is made of, side by side: pull request references, people, stage progress, loading and crash. */
const meta: Meta = {
  title: 'Shell/Building blocks',
  parameters: { layout: 'fullscreen' },
  beforeEach: () => stubApi(PEOPLE_ROUTES),
  decorators: [
    (Story) => (
      <QueryClientProvider client={storyClient()}>
        <MemoryRouter>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj

const LEDGER: PrRefDetails = {
  title: 'Split the ledger writer', author: 'Alice Smith', state: 'open', baseRef: 'main', headRef: 'asmith/ledger-writer-split',
}

function Block({ title, note, children }: { title: string; note: string; children: ReactNode }) {
  return (
    <Paper withBorder radius="md" p="md">
      <Stack gap="sm">
        <Stack gap={0}>
          <Text fw={700}>{title}</Text>
          <Text size="xs" c="dimmed">
            {note}
          </Text>
        </Stack>
        {children}
      </Stack>
    </Paper>
  )
}

function Crash(): ReactNode {
  throw new Error("Cannot read properties of undefined (reading 'findings')")
}

/** Everything but the hover cards, at rest. */
export const Gallery: Story = {
  render: () => (
    <SimpleGrid cols={{ base: 1, md: 2 }} spacing="md">
      <Block title="Pull request reference"
        note="A link to the code host, with the run beside it when there is one; plain text when the host is unknown.">
        <Table fz="xs">
          <Table.Tbody>
            <Table.Tr>
              <Table.Td>In a list</Table.Td>
              <Table.Td><PrRef repo="lumen/payments-api" number={612} runId="run-612" details={LEDGER} /></Table.Td>
            </Table.Tr>
            <Table.Tr>
              <Table.Td>With its owner, in a heading</Table.Td>
              <Table.Td><PrRef repo="lumen/payments-api" number={612} full size="sm" dimmed={false} /></Table.Td>
            </Table.Tr>
            <Table.Tr>
              <Table.Td>A repo on this machine (no code host)</Table.Td>
              <Table.Td><PrRef repo="payments-api" number={612} /></Table.Td>
            </Table.Tr>
          </Table.Tbody>
        </Table>
      </Block>
      <Block title="Person" note="A click opens the profile, hovering shows the card.">
        <Group gap="md">
          {['asmith', 'hmartin', 'druiz', 'ksato', 'renovate[bot]', 'pat-from-elsewhere'].map((login) => (
            <UserAvatar key={login} login={login} size="md" />
          ))}
        </Group>
        <Group gap="md">
          <UserAvatar login="asmith" withName />
          <UserAvatar login="hmartin" variant="letters" />
          <UserAvatar login="druiz" size="xs" withName />
          <UserAvatar login="ksato" faded withName />
          <UserAvatar login="asmith" size="lg" link={false} />
        </Group>
      </Block>
      <Block title="Stage progress" note="How far a workflow got: none done, part way, all done, and a long one.">
        <Stack gap={8}>
          <PipelineIndicator completed={0} total={4} />
          <PipelineIndicator completed={2} total={4} />
          <PipelineIndicator completed={5} total={5} />
          <PipelineIndicator completed={9} total={14} />
        </Stack>
      </Block>
      <Block title="A page that crashed" note="What a person sees instead of the page; the header stays.">
        <ErrorBoundary fallbackTitle="Reviews error">
          <Crash />
        </ErrorBoundary>
      </Block>
      <Block title="Loading a page" note="Shown after 200 ms.">
        <PageSkeleton />
      </Block>
      <Block title="Loading a panel, a card and a line" note="The three smaller shapes.">
        <PanelSkeleton />
        <CardSkeleton />
        <InlineSkeleton />
      </Block>
    </SimpleGrid>
  ),
}

/** The card a pull request reference opens on hover or focus. */
export const PullRequestCard: Story = {
  render: () => (
    <div style={{ minHeight: 220 }}>
      <PrRef repo="lumen/payments-api" number={612} runId="run-612" details={LEDGER} size="sm" />
    </div>
  ),
  play: async ({ canvasElement }) => {
    await userEvent.hover(await within(canvasElement).findByTestId('pr-ref'))
    await within(document.body).findByTestId('pr-ref-card')
  },
}

/** The card a person's avatar opens on hover. */
export const PersonCard: Story = {
  render: () => (
    <div style={{ minHeight: 280 }}>
      <UserAvatar login="hmartin" withName />
    </div>
  ),
  play: async ({ canvasElement }) => {
    await userEvent.hover(await within(canvasElement).findByTestId('user-avatar'))
    await within(document.body).findByText('hmartin@lumen.example')
  },
}

/** The strip over every page once a company gateway's session ran out and one reload did not bring it back. */
export const SessionExpired: Story = {
  beforeEach: () => {
    rememberGatewayMode(HEADER_IDENTITY_GATEWAY)
    // A reload that happened just now: the next sign-in failure shows the notice instead of reloading again.
    sessionStorage.setItem('antiphon.gatewayReloadAt', String(Date.now() - GATEWAY_RELOAD_WINDOW_MS / 2))
    recoverExpiredGatewaySession(() => undefined)
    return resetGatewaySessionForTests
  },
  render: () => (
    <div style={{ margin: '-2rem' }}>
      <GatewaySessionBanner onSignIn={() => undefined} />
    </div>
  ),
}
