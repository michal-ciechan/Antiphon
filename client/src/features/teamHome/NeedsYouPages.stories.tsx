import type { Meta, StoryObj } from '@storybook/react'
import { NOW, storyApi } from '../agents/agentsSeed'
import { AsksPage } from '../asks/AsksPage'
import { AttentionPage } from '../attention/AttentionPage'
import { apiPage, serveReviewApi, STORY_NOW } from '../review/apiPageSeed'
import { QUEUE, queueRoutes } from '../review/queue/queueSeed'
import { ReviewQueuePage } from '../review/ReviewQueuePage'
import { LENS_STORAGE_KEY } from './needsMeVisuals'
import { veryBusyRoutes } from './needsYouSeed'

/** The three pages that list what waits for a person (`/attention`, `/review-queue`, `/inbox`), on the same busy day. */
const meta: Meta = {
  title: 'Home/Needs you, the other pages',
  parameters: { layout: 'fullscreen', now: NOW },
}
export default meta

type Story = StoryObj

const onPhone = { viewport: { value: 'iphone12' } }
const serve = (api: () => () => void) => () => {
  window.localStorage.removeItem(LENS_STORAGE_KEY)
  return api()
}

export const Attention: Story = {
  beforeEach: serve(() => storyApi(veryBusyRoutes())),
  render: () => apiPage('/attention', '/attention', <AttentionPage />),
}
export const AttentionOnPhone: Story = { ...Attention, globals: onPhone }

export const ReviewQueue: Story = {
  parameters: { now: undefined },
  beforeEach: serve(serveReviewApi({ ...veryBusyRoutes(Date.parse(STORY_NOW)), ...queueRoutes(QUEUE) })),
  render: () => apiPage('/review-queue', '/review-queue', <ReviewQueuePage />),
}

export const Inbox: Story = {
  beforeEach: serve(() => storyApi(veryBusyRoutes())),
  render: () => apiPage('/inbox', '/inbox', <AsksPage />),
}
export const InboxOnPhone: Story = { ...Inbox, globals: onPhone }
