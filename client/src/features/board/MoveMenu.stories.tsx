import type { Meta, StoryObj } from '@storybook/react'
import { Stack } from '@mantine/core'
import { screen, userEvent, within } from 'storybook/test'
import type { CardRevisionDto, PlaceCardRequest } from '../../api/boards'
import { status } from '../../stories/support/stubApi'
import { BOARD_ID, NOW, inApp, storyApi } from '../agents/agentsSeed'
import { CardHistory } from './CardHistory'
import { COLUMNS, IMPORTED, REVISIONS, cardRoutes } from './cardSeed'
import { MoveMenu } from './MoveMenu'

const routes = cardRoutes(IMPORTED)

/** A card's menu: move, reorder, archive. */
const meta: Meta<typeof MoveMenu> = {
  title: 'Board/MoveMenu',
  component: MoveMenu,
  args: { boardId: BOARD_ID, card: IMPORTED, columns: COLUMNS },
  decorators: [inApp],
}
export default meta

type Story = StoryObj<typeof MoveMenu>

const openMenu = async (canvasElement: HTMLElement) =>
  userEvent.click(within(canvasElement).getByRole('button', { name: /Actions for/ }))

/** The server refuses a move after a reason was typed. */
export const MoveRefused: Story = {
  beforeEach: () => storyApi({
    ...routes, 'PATCH /api/cards/:id': status(409, { title: 'Conflict', detail: 'Somebody else changed this card a moment ago.' }),
  }),
  play: async ({ canvasElement }) => {
    await openMenu(canvasElement)
    await userEvent.click(await screen.findByTestId('move-to-Review'))
    await userEvent.type(await screen.findByRole('textbox', { name: /Reason/ }),
      'Finance confirmed the currency list, so this can be reviewed.')
    await userEvent.click(screen.getByRole('button', { name: 'Move' }))
  },
}

/** Moved to the top just now by Alice Smith: the history below says who did it. */
export const WhoReordered: Story = {
  beforeEach: () => {
    // The history answers the way the server does: it records the name it was sent.
    let made: CardRevisionDto[] = []
    return storyApi({
      ...routes,
      'GET /api/cards/:id/revisions': () => [...made, ...REVISIONS.slice(-2)],
      'PATCH /api/cards/:id/position': ({ body }) => {
        const { editedBy } = body as PlaceCardRequest
        made = [{
          ...REVISIONS[4], id: 'revision-new', revisionNumber: 7, createdAt: new Date(NOW).toISOString(), editedBy: editedBy ?? null,
        }]
        return IMPORTED
      },
    })
  },
  render: (args) => <Stack><MoveMenu {...args} /><CardHistory cardId={IMPORTED.id} columns={COLUMNS} /></Stack>,
  play: async ({ canvasElement }) => {
    await within(canvasElement).findByTestId('card-history')
    await openMenu(canvasElement)
    await userEvent.click(await screen.findByTestId('move-to-top'))
  },
}
